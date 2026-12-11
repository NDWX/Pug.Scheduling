#!/usr/bin/env pwsh
# The one entry point for testing, packing and publishing the Pug.Scheduling packages. The GitHub
# workflows call nothing else, and the same commands work on a developer's machine. Adapted from Pug.Sal's
# build/build.ps1: every package shares one version, the <Version> of the root Directory.Build.props.
#
#   build.ps1 -Stage test   [-SchemaRelease]
#   build.ps1 -Stage pack   [-Version 0.1.0 | -PreviewSuffix preview.<run>] [-SchemaRelease]
#   build.ps1 -Stage push   [-Source <feed>] [-DryRun]                      (NUGET_API_KEY in the environment)
#
# The test stage runs the completion gate of CLAUDE.md in the Release configuration. The Postgres tests
# start PostgreSQL in Testcontainers and need Docker; in a shell started before the account joined the
# docker group, run the whole script through `sg docker -c "pwsh build/build.ps1 -Stage test"`.
#
# The pack stage packs every packable project of the solution into <repo>/artifacts/dist (unless
# -ArtifactsDir says otherwise), each package with its symbol package (.snupkg), and checks that it
# produced exactly one package per packable project, all at the one version. The version is -Version
# when given, <Version>-<PreviewSuffix> with -PreviewSuffix (the develop branch's previews), and
# <Version>-dev.<UTC stamp> otherwise, so that a package packed on any other branch or machine can never
# be mistaken for the release of <Version>.
#
# The push stage pushes every package in dist/ to -Source (nuget.org by default). On nuget.org each
# .snupkg goes with its .nupkg; other feeds, such as GitHub Packages, take no symbol packages. A
# pre-release version (a preview, a dev build or a pre-release) whose X.Y.Z is already released on
# nuget.org is not pushed: it would sort before that release, so <Version> must be bumped first. -DryRun
# prints the push commands instead of running them; the nuget.org query still runs.
#
# -SchemaRelease builds, tests and packs as a release does (dotnet ... -p:SchemaRelease=true): the tests
# and the provider packages then fail while a schema plan is unreleased (docs/schema-steps.md).

[CmdletBinding()]
param(
	[Parameter( Mandatory )]
	[ValidateSet( 'test', 'pack', 'push' )]
	[string] $Stage,

	# pack stage: the full package version, for example 0.1.0 or 0.1.0-pre.202612110600
	[string] $Version,

	# pack stage: pack <Version>-<suffix>, for example preview.42
	[ValidatePattern( '^[0-9A-Za-z][0-9A-Za-z.-]*$' )]
	[string] $PreviewSuffix,

	# test and pack stages: build as a release, with -p:SchemaRelease=true
	[switch] $SchemaRelease,

	# push stage: the feed to push to
	[string] $Source = 'https://api.nuget.org/v3/index.json',

	# push stage: the package whose nuget.org versions tell whether the packed X.Y.Z is already
	# released; every package shares the version, so one stands for all of them
	[string] $ProbePackage = 'Pug.Scheduling',

	# push stage: print the push commands instead of running them
	[switch] $DryRun,

	[string] $ArtifactsDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RepoRoot = ( Resolve-Path ( Join-Path $PSScriptRoot '..' ) ).Path
$script:Solution = Join-Path $script:RepoRoot 'Pug.Scheduling.slnx'
$script:TestProject = Join-Path $script:RepoRoot 'tests/Pug.Scheduling.Tests'
$script:Props = Join-Path $script:RepoRoot 'Directory.Build.props'
$script:NuGetOrg = 'https://api.nuget.org/v3/index.json'

$artifacts = $ArtifactsDir ? [IO.Path]::GetFullPath( $ArtifactsDir ) : ( Join-Path $script:RepoRoot 'artifacts' )
$dist = Join-Path $artifacts 'dist'

# The arguments every build, test and pack shares. Release, as in Pug.Sal. -m:1 because parallel MSBuild
# occasionally crashes the build host ("Internal CLR error"), and the gate must be the same everywhere.
$script:BuildArguments = @( '-c', 'Release', '-m:1', '-nologo' ) + ( $SchemaRelease ? @( '-p:SchemaRelease=true' ) : @() )

# Runs a native command and throws on a non-zero exit code. -Capture returns stdout as one string.
# -Secret values are shown as *** wherever the command is echoed. Under -DryRun the push stage prints
# the command instead of running it, unless -ReadOnly says the command changes nothing.
function Invoke-Native
{
	param(
		[Parameter( Mandatory )] [string] $FilePath, [string[]] $Arguments = @(), [switch] $Capture,
		[string[]] $Secret = @(), [switch] $ReadOnly )

	$shown = ( $Arguments | ForEach-Object { $Secret -contains $_ ? '***' : $_ } ) -join ' '

	if( $DryRun -and -not $ReadOnly -and $Stage -eq 'push' )
	{
		Write-Host "[dry run] $FilePath $shown"
		return $null
	}

	Write-Host "> $FilePath $shown"

	if( $Capture )
	{
		$output = & $FilePath @Arguments | Out-String
	}
	else
	{
		& $FilePath @Arguments | Out-Host
	}

	if( $LASTEXITCODE -ne 0 )
	{
		throw "$FilePath exited with code $LASTEXITCODE"
	}

	if( $Capture )
	{
		return $output.TrimEnd()
	}
}

# A warning that GitHub Actions shows as an annotation on the run; a plain PowerShell warning locally.
function Write-Annotation
{
	param( [Parameter( Mandatory )] [string] $Title, [Parameter( Mandatory )] [string] $Message )

	if( $env:GITHUB_ACTIONS -eq 'true' )
	{
		Write-Host "::warning title=${Title}::$Message"
	}
	else
	{
		Write-Warning "${Title}: $Message"
	}
}

# The <Version> every package shares (Directory.Build.props).
function Get-ProjectVersion
{
	[xml] $props = Get-Content -Raw $script:Props
	$version = @( $props.Project.PropertyGroup | ForEach-Object { $_.SelectSingleNode( 'Version' ) } | Where-Object { $_ } )

	if( $version.Count -ne 1 )
	{
		throw 'Directory.Build.props must declare exactly one <Version>'
	}

	return $version[0].InnerText.Trim()
}

# UTC, 24-hour, so stamps sort in build order.
function Get-BuildStamp
{
	return [DateTime]::UtcNow.ToString( 'yyyyMMddHHmm', [Globalization.CultureInfo]::InvariantCulture )
}

# The version the pack stage packs; see the header.
function Resolve-PackVersion
{
	if( $Version -and $PreviewSuffix )
	{
		throw 'stage pack takes -Version or -PreviewSuffix, not both'
	}

	if( $Version )
	{
		return $Version
	}

	return "$( Get-ProjectVersion )-$( $PreviewSuffix ? $PreviewSuffix : "dev.$( Get-BuildStamp )" )"
}

# The package identifiers of the solution's packable projects, as MSBuild evaluates them. The test and
# benchmarking projects set IsPackable to false.
function Get-PackableIds
{
	$listing = Invoke-Native -FilePath 'dotnet' -Capture -ReadOnly -Arguments @( 'sln', $script:Solution, 'list' )
	$paths = @( "$listing" -split "`n" | ForEach-Object Trim | Where-Object { $_ -like '*.csproj' } )

	$ids = foreach( $relative in $paths )
	{
		$json = Invoke-Native -FilePath 'dotnet' -Capture -ReadOnly -Arguments @(
			'msbuild', ( Join-Path $script:RepoRoot $relative ), '-nologo', '-getProperty:IsPackable', '-getProperty:PackageId' )

		$evaluation = ( $json | ConvertFrom-Json ).Properties

		if( $evaluation.IsPackable -eq 'true' )
		{
			$evaluation.PackageId
		}
	}

	return @( $ids | Sort-Object )
}

# The identifier and version each .nupkg in dist/ declares in its nuspec. The file name alone cannot be
# split into the two, since package identifiers contain dots.
function Get-Packages
{
	$packages = foreach( $file in Get-ChildItem -File -Path $dist -Filter '*.nupkg' -ErrorAction SilentlyContinue | Sort-Object Name )
	{
		$zip = [IO.Compression.ZipFile]::OpenRead( $file.FullName )

		try
		{
			# the nuspec is the one .nuspec entry at the package's root
			$entry = @( $zip.Entries | Where-Object { $_.FullName -notlike '*/*' -and $_.Name -like '*.nuspec' } )

			if( $entry.Count -ne 1 )
			{
				throw "$( $file.Name ) holds $( $entry.Count ) nuspec files at its root instead of one"
			}

			$reader = [IO.StreamReader]::new( $entry[0].Open() )

			try
			{
				[xml] $nuspec = $reader.ReadToEnd()
			}
			finally
			{
				$reader.Dispose()
			}
		}
		finally
		{
			$zip.Dispose()
		}

		[pscustomobject]@{
			Id      = $nuspec.package.metadata.id
			Version = $nuspec.package.metadata.version
			File    = $file
		}
	}

	return @( $packages )
}

# Throws unless dist/ holds exactly one package per packable project, each at -Expected and with its
# symbol package, and nothing else.
function Assert-PackedPackages
{
	param( [Parameter( Mandatory )] [string] $Expected )

	$packages = Get-Packages
	$packable = Get-PackableIds
	$problems = [Collections.Generic.List[string]]::new()

	foreach( $missing in $packable | Where-Object { $packages.Id -notcontains $_ } )
	{
		$problems.Add( "no package for the packable project $missing" )
	}

	foreach( $package in $packages )
	{
		if( $packable -notcontains $package.Id )
		{
			$problems.Add( "$( $package.File.Name ) is not the package of a packable project of the solution" )
		}

		if( @( $packages | Where-Object Id -eq $package.Id ).Count -ne 1 -and $problems -notcontains "more than one package of $( $package.Id )" )
		{
			$problems.Add( "more than one package of $( $package.Id )" )
		}

		# NuGet compares versions ignoring case
		if( $package.Version -ne $Expected )
		{
			$problems.Add( "$( $package.File.Name ) declares version $( $package.Version ), not $Expected" )
		}

		$symbols = [IO.Path]::ChangeExtension( $package.File.FullName, '.snupkg' )

		if( -not ( Test-Path -LiteralPath $symbols ) )
		{
			$problems.Add( "$( $package.File.Name ) has no symbol package $( Split-Path -Leaf $symbols )" )
		}
	}

	$known = @( $packages | ForEach-Object { $_.File.Name, [IO.Path]::ChangeExtension( $_.File.Name, '.snupkg' ) } )

	foreach( $stray in Get-ChildItem -File -Path $dist | Where-Object { $known -notcontains $_.Name } )
	{
		$problems.Add( "$( $stray.Name ) is not a package or symbol package of a packed project" )
	}

	if( $problems )
	{
		throw "the pack is not one package per packable project at ${Expected}:`n  $( $problems -join "`n  " )"
	}

	Write-Host "packed $( $packages.Count ) packages, one per packable project ($( $packable.Count )), each with its symbol package, at $Expected into $dist"
}

# The versions of a package on nuget.org, unlisted ones included (none for a package never pushed).
function Get-PublishedVersions
{
	param( [Parameter( Mandatory )] [string] $PackageId )

	$uri = "https://api.nuget.org/v3-flatcontainer/$( $PackageId.ToLowerInvariant() )/index.json"
	Write-Host "> GET $uri"
	$response = Invoke-RestMethod -Uri $uri -SkipHttpErrorCheck -StatusCodeVariable status

	if( $status -eq 404 )
	{
		return @()
	}

	if( $status -ne 200 )
	{
		throw "nuget.org answered $status for $uri"
	}

	return @( $response.versions )
}

switch( $Stage )
{
	# The completion gate (CLAUDE.md): the solution builds without warnings, then the tests pass, the
	# Postgres ones against a Testcontainers container (Docker required). The tests run on the build
	# just made (--no-build), so they test exactly what was built.
	'test'
	{
		Invoke-Native -FilePath 'dotnet' -Arguments ( @( 'build', $script:Solution, '-warnaserror' ) + $script:BuildArguments )
		Invoke-Native -FilePath 'dotnet' -Arguments ( @( 'test', $script:TestProject, '--no-build' ) + $script:BuildArguments )
	}

	# Every packable project at one version, with symbol packages (Directory.Build.props sets
	# IncludeSymbols). The other Pug.Scheduling packages become exact-version dependencies
	# (Directory.Build.targets), so the version passed here is also the version every dependency names.
	'pack'
	{
		$packVersion = Resolve-PackVersion

		if( Test-Path $dist )
		{
			Remove-Item -Recurse -Force $dist
		}

		Invoke-Native -FilePath 'dotnet' -Arguments ( @(
			'pack', $script:Solution, '-warnaserror', '-o', $dist, "-p:Version=$packVersion" ) + $script:BuildArguments )

		Assert-PackedPackages -Expected $packVersion
	}

	# See the header. A version already on the feed is skipped (--skip-duplicate), so a re-run after a
	# partial push completes it.
	'push'
	{
		$packages = Get-Packages

		if( -not $packages )
		{
			throw "nothing to push: $dist has no packages"
		}

		$versions = @( $packages.Version | Sort-Object -Unique )

		if( $versions.Count -ne 1 )
		{
			throw "the packages in $dist are at several versions: $( $versions -join ', ' )"
		}

		$packageVersion = $versions[0]
		$release = $packageVersion -replace '[-+].*$', ''

		if( $packageVersion -ne $release )
		{
			$published = Get-PublishedVersions $ProbePackage

			if( $published -contains $release )
			{
				Write-Annotation -Title 'Packages not pushed' -Message (
					"$ProbePackage $release is already released on nuget.org, so the pre-release $packageVersion would sort before it. " +
					"Bump <Version> in Directory.Build.props on develop past $release." )

				return
			}

			Write-Host "$ProbePackage $release is not on nuget.org yet; pushing $packageVersion"
		}

		if( -not $DryRun -and -not $env:NUGET_API_KEY )
		{
			throw 'stage push needs NUGET_API_KEY in the environment'
		}

		$key = $DryRun ? 'NUGET_API_KEY' : $env:NUGET_API_KEY

		foreach( $package in $packages )
		{
			$arguments = @( 'nuget', 'push', $package.File.FullName, '--api-key', $key, '--source', $Source, '--skip-duplicate' )

			# dotnet nuget push sends the .snupkg beside a .nupkg to the same source; only nuget.org
			# takes symbol packages
			if( $Source -ne $script:NuGetOrg )
			{
				$arguments += '--no-symbols'
			}

			Invoke-Native -FilePath 'dotnet' -Secret $key -Arguments $arguments
		}
	}
}
