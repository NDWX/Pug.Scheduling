#!/usr/bin/env pwsh
# The one entry point for testing, packing and releasing the Pug.Scheduling packages. The GitHub
# workflows call nothing else, and the same commands work on a developer's machine (RELEASING.md).
# Adapted from Pug.Sal's build/build.ps1: every package shares one version, the <Version> of the root
# Directory.Build.props.
#
#   build.ps1 -Stage identify     [-Ref refs/tags/scheduling-v0.1.0] [-SchemaRelease]
#   build.ps1 -Stage test         [-Version 0.1.0 | -PreviewSuffix preview.<run>] [-SchemaRelease]
#   build.ps1 -Stage pack         [-Version 0.1.0 | -PreviewSuffix preview.<run>] [-SchemaRelease]
#   build.ps1 -Stage schema-files
#   build.ps1 -Stage checksums
#   build.ps1 -Stage push         [-Source <feed>] [-DryRun]                       (NUGET_API_KEY in the environment)
#   build.ps1 -Stage release      -Tag scheduling-v0.1.0 -Version 0.1.0 [-Prerelease] [-DryRun]   (GH_TOKEN in the environment)
#
# identify decides what a git ref builds and writes it to the workflow's outputs (GITHUB_OUTPUT): the
# tag scheduling-v<X.Y.Z> releases X.Y.Z, the tag scheduling-pre-v<X.Y.Z> the pre-release
# X.Y.Z-pre.<UTC stamp>, and any other ref (a dry run, a local run) builds <Version>-dev.<UTC stamp> and
# releases nothing. A tag's X.Y.Z must equal <Version>, its commit must be on the main branch of the
# remote 'origin', and its GitHub release must not be published yet. Only a release tag builds with
# -SchemaRelease, unless -SchemaRelease asks a dry run to, which then builds <Version> itself, as the
# release tag would (it still publishes nothing).
#
# The test stage runs the completion gate of CLAUDE.md in the Release configuration, built at the full
# version that the pack stage will pack: the packages hold the very assemblies the tests ran ("built
# once"). The version is -Version when given, <Version>-<PreviewSuffix> with -PreviewSuffix (the develop
# branch's previews), and <Version>-dev.<UTC stamp> otherwise, so that a build on any other branch or
# machine can never be mistaken for the release of <Version>. The Postgres tests start PostgreSQL in
# Testcontainers and need Docker; in a shell started before the account joined the docker group, run the
# script through `sg docker -c "pwsh build/build.ps1 -Stage test"`. Once the tests pass, the stage
# records what it built (the version, -SchemaRelease, the commit, and whether the working tree had
# uncommitted changes) in <artifacts>/build.json. Uncommitted changes fail the stage on GitHub Actions,
# where the build must be exactly the commit, and only warn locally, so that a change can be tried
# before it is committed; the pack stage repeats the warning.
#
# The pack stage packs that build with `dotnet pack --no-build`, into <artifacts>/dist. It takes the same
# version arguments and -SchemaRelease as the test stage, and fails before packing unless they, and the
# commit, match what the test stage recorded; without a version argument it packs the recorded version,
# since a new dev stamp could never match. It then checks that dist/ holds exactly one package and one
# symbol package per packable project, all at that version, and that every assembly in the packages
# carries that version and commit, which a rebuild after the tests would have changed.
#
# The schema-files stage writes, into dist/, the SQL files for database administrators of a release
# build (docs/schema-steps.md, "Applying the schema"), through build/Pug.Scheduling.SchemaFiles as the
# test stage built it. Run it after pack, which empties dist/ first.
#
# The checksums stage writes dist/SHA256SUMS, covering every other file in dist/.
#
# The push stage pushes every package in dist/ to -Source (nuget.org by default). On nuget.org each
# .snupkg goes with its .nupkg; other feeds, such as GitHub Packages, take no symbol packages. nuget.org
# takes only the versions a tag builds, X.Y.Z and X.Y.Z-pre.<stamp>, and refuses any other (a dev build or
# a preview), since a version pushed there is permanent. A pre-release version whose X.Y.Z is already
# released on nuget.org would sort before that release, so <Version> must be bumped first: pushing one to
# nuget.org fails, and pushing one to another feed (develop's previews to GitHub Packages) is skipped with
# a warning.
#
# The release stage creates a draft GitHub release for -Tag holding exactly what is in dist/ (run
# checksums first, so that SHA256SUMS is among it), through the gh CLI. It first checks that every package
# in dist/ is at -Version, and that -Version and -Prerelease are what -Tag builds. A draft that already
# exists is brought in line with dist/; a published release is never touched, because its assets are
# immutable.
#
# -DryRun prints the commands that push or release would run instead of running them. The push stage's
# nuget.org query still runs; the release stage's listing of the existing releases is printed too, so a
# dry run of it always shows the command that creates the draft.
#
# -SchemaRelease builds, tests and packs as a release does (dotnet ... -p:SchemaRelease=true): the tests
# and the provider packages then fail while a schema plan is unreleased, and the tests fail when the
# newest schema release is named after a version newer than the packages' (docs/schema-steps.md).

[CmdletBinding()]
param(
	[Parameter( Mandatory )]
	[ValidateSet( 'identify', 'test', 'pack', 'schema-files', 'checksums', 'push', 'release' )]
	[string] $Stage,

	# identify stage: the git ref being built; a release or pre-release tag decides the version
	[string] $Ref = $env:GITHUB_REF,

	# test and pack stages: the full package version, for example 0.1.0 or 0.1.0-pre.202612110600;
	# release stage: the version the release is titled with
	[string] $Version,

	# test and pack stages: build and pack <Version>-<suffix>, for example preview.42
	[ValidatePattern( '^[0-9A-Za-z][0-9A-Za-z.-]*$' )]
	[string] $PreviewSuffix,

	# test and pack stages: build, test and pack as a release, with -p:SchemaRelease=true;
	# identify stage: a dry run (no tag) that builds as a release would
	[switch] $SchemaRelease,

	# release stage: the tag to release, and whether it is a pre-release
	[string] $Tag,

	[switch] $Prerelease,

	# push stage: the feed to push to
	[string] $Source = 'https://api.nuget.org/v3/index.json',

	# identify and push stages: the package whose nuget.org versions tell whether an X.Y.Z is already
	# released; every package shares the version, so one stands for all of them
	[string] $ProbePackage = 'Pug.Scheduling',

	# push and release stages: print the commands instead of running them
	[switch] $DryRun,

	[string] $ArtifactsDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RepoRoot = ( Resolve-Path ( Join-Path $PSScriptRoot '..' ) ).Path
$script:Solution = Join-Path $script:RepoRoot 'Pug.Scheduling.slnx'
$script:TestProject = Join-Path $script:RepoRoot 'tests/Pug.Scheduling.Tests'
$script:SchemaFilesProject = Join-Path $script:RepoRoot 'build/Pug.Scheduling.SchemaFiles'
$script:Props = Join-Path $script:RepoRoot 'Directory.Build.props'
$script:PluginManifest = Join-Path $script:RepoRoot 'claude/pug-scheduling/.claude-plugin/plugin.json'
$script:NuGetOrg = 'https://api.nuget.org/v3/index.json'

# scheduling-v1.2.3 is a release; scheduling-pre-v1.2.3 a pre-release. At 1.0 each version line gets a
# prefix of its own (scheduling_server-v and so on), which the underscore keeps out of these patterns.
$script:TagPattern = '^scheduling(?<pre>-pre)?-v(?<version>\d+\.\d+\.\d+)$'

# The variables a tag build needs in order to publish: the nuget.org profile that trusted publishing logs
# in as. identify fails on any tag, release or pre-release, while one is missing, before anything is built.
$script:PublishingVariables = @( 'NUGET_USER' )

$artifacts = $ArtifactsDir ? [IO.Path]::GetFullPath( $ArtifactsDir ) : ( Join-Path $script:RepoRoot 'artifacts' )
$dist = Join-Path $artifacts 'dist'

# What the test stage built, read by the pack and schema-files stages.
$script:BuildRecord = Join-Path $artifacts 'build.json'

# The arguments every build, test and pack shares. Release, as in Pug.Sal. -m:1 because parallel MSBuild
# occasionally crashes the build host ("Internal CLR error"), and the gate must be the same everywhere.
$script:BuildArguments = @( '-c', 'Release', '-m:1', '-nologo' ) + ( $SchemaRelease ? @( '-p:SchemaRelease=true' ) : @() )

# Runs a native command and throws on a non-zero exit code. -Capture returns stdout as one string.
# -Secret values are shown as *** wherever the command is echoed. Under -DryRun the push and release
# stages print the command instead of running it, unless -ReadOnly says the command changes nothing.
function Invoke-Native
{
	param(
		[Parameter( Mandatory )] [string] $FilePath, [string[]] $Arguments = @(), [switch] $Capture,
		[string[]] $Secret = @(), [switch] $ReadOnly )

	$shown = ( $Arguments | ForEach-Object { $Secret -contains $_ ? '***' : $_ } ) -join ' '

	if( $DryRun -and -not $ReadOnly -and $Stage -in 'push', 'release' )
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

# The pug-scheduling Claude Code plugin is versioned with the packages: every <Version> bump bumps
# claude/pug-scheduling/.claude-plugin/plugin.json in the same commit (RELEASING.md).
function Assert-PluginVersion
{
	$pluginVersion = ( Get-Content -Raw $script:PluginManifest | ConvertFrom-Json ).version
	$projectVersion = Get-ProjectVersion

	if( $pluginVersion -ne $projectVersion )
	{
		throw "plugin.json declares version $pluginVersion but Directory.Build.props declares $projectVersion; bump both together (RELEASING.md)"
	}
}

# UTC, 24-hour, so stamps sort in build order.
function Get-BuildStamp
{
	return [DateTime]::UtcNow.ToString( 'yyyyMMddHHmm', [Globalization.CultureInfo]::InvariantCulture )
}

# The commit the working tree is at.
function Get-Commit
{
	return Invoke-Native -FilePath 'git' -Capture -ReadOnly -Arguments @( '-C', $script:RepoRoot, 'rev-parse', 'HEAD' )
}

# The version that -Version or -PreviewSuffix asks the test and pack stages for, or null when neither is
# given; the test stage then builds a new dev version and the pack stage packs the recorded one. Both
# stages resolve their arguments here, so the same arguments always mean the same version.
function Resolve-RequestedVersion
{
	if( $Version -and $PreviewSuffix )
	{
		throw "stage $Stage takes -Version or -PreviewSuffix, not both"
	}

	if( $Version )
	{
		return $Version
	}

	if( $PreviewSuffix )
	{
		return "$( Get-ProjectVersion )-$PreviewSuffix"
	}

	return $null
}

# What the test stage built (see the header), or an error telling how to make it.
function Read-BuildRecord
{
	if( -not ( Test-Path -LiteralPath $script:BuildRecord ) )
	{
		throw "no tested build to $( $Stage ): $script:BuildRecord is missing. Run -Stage test first, with the same -Version, -PreviewSuffix and -SchemaRelease, and the same -ArtifactsDir"
	}

	return Get-Content -Raw -LiteralPath $script:BuildRecord | ConvertFrom-Json
}

# Throws unless the commit is still the one the test stage built: the packages would otherwise name a
# commit (in their nuspec, through Source Link) that their assemblies were not built from.
function Assert-RecordedCommit
{
	param( [Parameter( Mandatory )] $Record )

	$commit = Get-Commit

	if( $commit -ne $Record.commit )
	{
		throw "the tested build is of commit $( $Record.commit ), but the working tree is at $commit; run -Stage test again"
	}
}

# Stage outputs for the workflow (GITHUB_OUTPUT), echoed for a local run.
function Write-StageOutputs
{
	param( [Parameter( Mandatory )] [System.Collections.IDictionary] $Values )

	foreach( $entry in $Values.GetEnumerator() )
	{
		$value = $entry.Value -is [bool] ? $entry.Value.ToString().ToLowerInvariant() : "$( $entry.Value )"
		Write-Host "$( $entry.Key )=$value"

		if( $env:GITHUB_OUTPUT )
		{
			Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "$( $entry.Key )=$value"
		}
	}
}

# What a ref builds. A tag decides the version, which must match <Version>; any other ref (a branch,
# through workflow_dispatch, or a local run) builds <Version>-dev.<stamp> and releases nothing. Only a
# release tag builds with -SchemaRelease; a dry run does when asked to, and then builds <Version> itself,
# so that a dry run meets every check that only a stable version meets (NuGet's warning NU5104, for a
# stable package with a pre-release dependency, would otherwise first fail the release tag's run).
function Resolve-BuildIdentity
{
	param( [string] $Ref )

	$projectVersion = Get-ProjectVersion
	$tag = $Ref -like 'refs/tags/*' ? $Ref.Substring( 'refs/tags/'.Length ) : $null

	if( -not $tag )
	{
		return [ordered]@{
			version        = $SchemaRelease ? $projectVersion : "$projectVersion-dev.$( Get-BuildStamp )"
			prerelease     = -not $SchemaRelease
			release        = $false
			tag            = ''
			schema_release = [bool] $SchemaRelease
		}
	}

	$match = [regex]::Match( $tag, $script:TagPattern )

	if( -not $match.Success )
	{
		throw "tag '$tag' is not scheduling-v<X.Y.Z> or scheduling-pre-v<X.Y.Z>"
	}

	$baseVersion = $match.Groups['version'].Value

	if( $baseVersion -ne $projectVersion )
	{
		throw "tag '$tag' names version $baseVersion but Directory.Build.props declares $projectVersion"
	}

	$prerelease = $match.Groups['pre'].Success

	return [ordered]@{
		version        = $prerelease ? "$baseVersion-pre.$( Get-BuildStamp )" : $baseVersion
		prerelease     = $prerelease
		release        = $true
		tag            = $tag
		schema_release = -not $prerelease
	}
}

# Release and pre-release tags go on the main branch, after develop is merged into it (RELEASING.md).
# The commit being built (HEAD, the tagged commit in the workflow) must be on origin's main, fetched
# afresh. The workflow checks out the whole history (fetch-depth: 0), which the ancestry check needs.
function Assert-OnMain
{
	param( [Parameter( Mandatory )] [string] $Tag )

	if( ( Invoke-Native -FilePath 'git' -Capture -ReadOnly -Arguments @( '-C', $script:RepoRoot, 'rev-parse', '--is-shallow-repository' ) ) -eq 'true' )
	{
		throw "the repository is a shallow clone, so whether tag '$Tag' is on main cannot be checked; check it out with its whole history (actions/checkout's fetch-depth: 0)"
	}

	try
	{
		Invoke-Native -FilePath 'git' -ReadOnly -Arguments @(
			'-C', $script:RepoRoot, 'fetch', '--quiet', '--no-tags', 'origin', '+refs/heads/main:refs/remotes/origin/main' )
	}
	catch
	{
		throw "the main branch of the remote 'origin' could not be fetched ($( $_.Exception.Message )); release tags go on main, so origin must have one"
	}

	$commit = Get-Commit

	# exit code 0: an ancestor of origin/main (or its tip); 1: not one; anything else: an error
	& git -C $script:RepoRoot merge-base --is-ancestor $commit 'refs/remotes/origin/main'

	switch( $LASTEXITCODE )
	{
		0 { Write-Host "commit $commit is on origin/main" }
		1 { throw "tag '$Tag' is on commit $commit, which is not on origin/main; merge develop into main and tag main (RELEASING.md)" }
		default { throw "git merge-base exited with code $LASTEXITCODE while checking that $commit is on origin/main" }
	}
}

# A tag publishes to nuget.org, so the variables that publishing needs must be set before anything is
# built. The workflow passes them from repository variables.
function Assert-PublishingVariables
{
	param( [Parameter( Mandatory )] [string] $Tag )

	$missing = @( $script:PublishingVariables | Where-Object { -not [Environment]::GetEnvironmentVariable( $_ ) } )

	if( $missing )
	{
		throw "tag '$Tag' publishes to nuget.org, but these variables are not set: $( $missing -join ', ' ) (RELEASING.md, One-time setup)"
	}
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

# A release (not pre-release) version may be on nuget.org already only from this same commit, as when a
# release is re-run. The push skips duplicates, so a scheduling-v tag moved to another commit would
# otherwise draft a GitHub release of new binaries while nuget.org keeps the old ones. Every project under
# src is packable under its project name, and its nuspec records the commit it was packed from.
function Assert-VersionUnpublished
{
	param( [Parameter( Mandatory )] [string] $Version )

	$commit = Get-Commit

	$conflicts = foreach( $project in Get-ChildItem -File -Path ( Join-Path $script:RepoRoot 'src' ) -Filter '*.csproj' -Recurse )
	{
		$id = $project.BaseName.ToLowerInvariant()

		if( ( Get-PublishedVersions $project.BaseName ) -notcontains $Version )
		{
			continue
		}

		[xml] $nuspec = ( Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$id/$Version/$id.nuspec" ).Content
		$published = $nuspec.package.metadata.repository.commit

		if( $published -ne $commit )
		{
			"$( $project.BaseName ) (from $( $published ? $published : 'an unknown commit' ))"
		}
	}

	if( $conflicts )
	{
		throw "version $Version is already on nuget.org from another commit: $( @( $conflicts ) -join ', ' ); bump <Version> instead of moving a release tag (RELEASING.md)"
	}
}

# Two checks of a pre-release tag against nuget.org, before anything is built:
# - X.Y.Z must not be released there yet: its pre-release would sort before the release.
# - No X.Y.Z-pre.<stamp> there may come from the commit being built. Each run of a pre-release tag's
#   identify stage stamps a new version, so re-running the whole workflow ("Re-run all jobs") after its
#   nuget job pushed would publish a second pre-release of the same commit, beside what the first push
#   left, which may be a partial set; "Re-run failed jobs" keeps the first run's stamp and packages.
#   Moving the tag to the same commit is refused for the same reason. The push sends the packages in name
#   order, so the probe package, Pug.Scheduling, whose file name sorts first, is on nuget.org whenever any
#   package of a pre-release is; its nuspec records the commit it was packed from.
function Assert-PreReleaseAllowed
{
	param( [Parameter( Mandatory )] [string] $BaseVersion )

	$published = Get-PublishedVersions $ProbePackage

	if( $published -contains $BaseVersion )
	{
		throw "$ProbePackage $BaseVersion is already released on nuget.org, so its pre-release would sort before it; bump <Version> past $BaseVersion (RELEASING.md)"
	}

	$commit = Get-Commit
	$id = $ProbePackage.ToLowerInvariant()

	$same = foreach( $version in $published | Where-Object { $_ -like "$BaseVersion-pre.*" } )
	{
		[xml] $nuspec = ( Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.nuspec" ).Content

		if( $nuspec.package.metadata.repository.commit -eq $commit )
		{
			$version
		}
	}

	if( $same )
	{
		throw "commit $commit already has the pre-release $( @( $same ) -join ', ' ) on nuget.org. To finish a run that failed after its nuget job pushed, use 'Re-run failed jobs', which keeps its version; to make a new pre-release, tag a new commit (RELEASING.md)"
	}
}

# The repository on GitHub, as owner/name: GH_REPO or GITHUB_REPOSITORY (set on GitHub Actions), else the
# remote 'origin' when it is a github.com URL.
function Get-GitHubRepository
{
	foreach( $name in 'GH_REPO', 'GITHUB_REPOSITORY' )
	{
		if( [Environment]::GetEnvironmentVariable( $name ) )
		{
			return [Environment]::GetEnvironmentVariable( $name )
		}
	}

	$origin = Invoke-Native -FilePath 'git' -Capture -ReadOnly -Arguments @( '-C', $script:RepoRoot, 'remote', 'get-url', 'origin' )

	if( $origin -match 'github\.com[:/](?<repository>[^/]+/[^/]+?)(\.git)?/?$' )
	{
		return $Matches['repository']
	}

	throw "the GitHub repository cannot be told from the remote 'origin' ($origin); set GH_REPO to owner/name"
}

# A tag whose GitHub release is published is finished: the release's assets are immutable, so the release
# stage would fail, but only after the nuget job had pushed new packages, which cannot be undone. A draft
# is fine: a re-run or a moved pre-release tag replaces its assets. GitHub's "release by tag" endpoint
# returns only a published release, which is visible to any token that can read the repository (GH_TOKEN
# or GITHUB_TOKEN; anonymous for a public repository, with a lower rate limit). GITHUB_API_URL, which
# GitHub Actions sets, names another API host.
function Assert-ReleaseNotPublished
{
	param( [Parameter( Mandatory )] [string] $Tag )

	$api = $env:GITHUB_API_URL ? $env:GITHUB_API_URL.TrimEnd( '/' ) : 'https://api.github.com'
	$uri = "$api/repos/$( Get-GitHubRepository )/releases/tags/$Tag"
	$token = $env:GH_TOKEN ? $env:GH_TOKEN : $env:GITHUB_TOKEN
	$headers = @{ Accept = 'application/vnd.github+json' }

	if( $token )
	{
		$headers.Authorization = "Bearer $token"
	}

	Write-Host "> GET $uri"
	$release = Invoke-RestMethod -Uri $uri -Headers $headers -SkipHttpErrorCheck -StatusCodeVariable status

	if( $status -eq 404 )
	{
		Write-Host "tag '$Tag' has no published GitHub release"
		return
	}

	if( $status -ne 200 )
	{
		throw "GitHub answered $status for $uri"
	}

	if( -not $release.draft )
	{
		throw "the GitHub release of tag '$Tag' is already published, so this tag is finished: its assets cannot be replaced, and its packages are on nuget.org. Release a new version instead (RELEASING.md)"
	}
}

# The package identifiers of the solution's packable projects, as MSBuild evaluates them. The test,
# benchmarking and build-tool projects set IsPackable to false.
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

# Throws unless every assembly in every package of dist/ was built at -Expected from -Commit: its
# informational version is -Expected, followed by "+<commit>" when Source Link added the commit. The
# pack stage packs with --no-build, so an assembly of another version or commit means the build output
# changed after the test stage (a build in between, in the Release configuration), and the packages
# would not hold what the tests ran. On Linux and macOS, .NET reads FileVersionInfo.ProductVersion from
# the assembly's AssemblyInformationalVersion attribute, as the Windows version resource holds it.
function Assert-PackedAssemblies
{
	param( [Parameter( Mandatory )] [string] $Expected, [Parameter( Mandatory )] [string] $Commit )

	$scratch = Join-Path $artifacts 'packed-assemblies'
	$problems = [Collections.Generic.List[string]]::new()
	$checked = 0

	foreach( $package in Get-Packages )
	{
		if( Test-Path $scratch )
		{
			Remove-Item -Recurse -Force $scratch
		}

		$zip = [IO.Compression.ZipFile]::OpenRead( $package.File.FullName )

		try
		{
			$assemblies = @( $zip.Entries | Where-Object { $_.FullName -like 'lib/*.dll' } )

			if( -not $assemblies )
			{
				$problems.Add( "$( $package.File.Name ) holds no assembly under lib/" )
			}

			foreach( $entry in $assemblies )
			{
				$path = Join-Path $scratch $entry.FullName
				$null = New-Item -ItemType Directory -Force -Path ( Split-Path -Parent $path )
				[IO.Compression.ZipFileExtensions]::ExtractToFile( $entry, $path )

				$informational = [Diagnostics.FileVersionInfo]::GetVersionInfo( $path ).ProductVersion
				$built = $informational -replace '\+.*$', ''
				$metadata = $informational -match '\+(?<commit>.*)$' ? $Matches['commit'] : $null

				if( $built -ne $Expected -or ( $metadata -and $metadata -ne $Commit ) )
				{
					$problems.Add( "$( $package.File.Name ): $( $entry.FullName ) was built as $informational" )
				}

				$checked++
			}
		}
		finally
		{
			$zip.Dispose()
		}
	}

	if( Test-Path $scratch )
	{
		Remove-Item -Recurse -Force $scratch
	}

	if( $problems )
	{
		throw "the packages do not hold the tested build ($Expected, commit $Commit); run -Stage test again, then pack:`n  $( $problems -join "`n  " )"
	}

	Write-Host "checked $checked packed assemblies: each was built at $Expected from commit $Commit"
}

# Creates the draft release for -Tag from dist/, or replaces the assets of the draft a previous run
# left. A published release is an error: its assets cannot be replaced. A release (not a pre-release)
# attaches the SQL files for database administrators, which the schema-files stage writes.
function Publish-GitHubRelease
{
	if( -not $Tag )
	{
		throw 'stage release needs -Tag'
	}

	if( $Tag -notmatch $script:TagPattern )
	{
		throw "'$Tag' is not scheduling-v<X.Y.Z> or scheduling-pre-v<X.Y.Z>"
	}

	if( -not $Version )
	{
		throw 'stage release needs -Version'
	}

	# -Version and -Prerelease must be what the tag builds (identify's version), and every package in dist/
	# must be at -Version, so the draft can only describe the packages it holds.
	$tagMatch = [regex]::Match( $Tag, $script:TagPattern )
	$tagPrerelease = $tagMatch.Groups['pre'].Success
	$tagVersion = $tagMatch.Groups['version'].Value

	if( [bool] $Prerelease -ne $tagPrerelease )
	{
		throw "tag '$Tag' is a $( $tagPrerelease ? 'pre-release' : 'release' ), but -Prerelease is $( $Prerelease ? 'set' : 'not set' )"
	}

	$expectedForm = $tagPrerelease ? "^$( [regex]::Escape( $tagVersion ) )-pre\.\d+$" : "^$( [regex]::Escape( $tagVersion ) )$"

	if( $Version -notmatch $expectedForm )
	{
		throw "tag '$Tag' builds $( $tagPrerelease ? "$tagVersion-pre.<stamp>" : $tagVersion ), not $Version"
	}

	$wrong = @( Get-Packages | Where-Object Version -ne $Version )

	if( $wrong )
	{
		throw "packages in $dist are not at ${Version}: $( ( $wrong | ForEach-Object { "$( $_.File.Name ) ($( $_.Version ))" } ) -join ', ' )"
	}

	$files = @( Get-ChildItem -File -Path $dist -ErrorAction SilentlyContinue | Sort-Object Name )

	if( -not $files )
	{
		throw "nothing to release: $dist is empty"
	}

	if( $files.Name -notcontains 'SHA256SUMS' )
	{
		throw "$dist has no SHA256SUMS; run -Stage checksums first"
	}

	$sql = @( $files | Where-Object Extension -eq '.sql' )

	if( -not $Prerelease -and -not $sql )
	{
		throw "$dist has no SQL files for database administrators; a release attaches them (run -Stage schema-files after pack)"
	}

	if( $Prerelease -and $sql )
	{
		throw "$dist holds SQL files for database administrators, which a pre-release does not attach: $( $sql.Name -join ', ' )"
	}

	$title = "Pug.Scheduling $Version"
	$notes = "$title. The packages are published to nuget.org; verify these copies against SHA256SUMS."

	if( $sql )
	{
		$notes += ' The pug-scheduling-<provider>-*.sql files apply the schedule store''s schema by hand, for a database that no migration tool manages: the file named after this version creates it in a new database, and each <release>-to-' + $Version + ' file upgrades a database at that schema release (docs/schema-steps.md, "Applying the schema").'
	}

	$paths = @( $files | ForEach-Object FullName )

	# the releases API lists drafts, which a lookup by tag does not reliably find; the tag is validated
	# above, so it is safe inside the jq program
	$listing = Invoke-Native -FilePath 'gh' -Capture -Arguments @(
		'api', '--paginate', 'repos/{owner}/{repo}/releases?per_page=100', '--jq',
		".[] | select( .tag_name == `"$Tag`" ) | { draft, assets: [ .assets[].name ] } | tojson" )

	$found = @( "$listing" -split "`n" | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json } )

	if( $found | Where-Object { -not $_.draft } )
	{
		throw "release $Tag is already published and its assets are immutable; delete the release (not the tag) or release a new version"
	}

	if( -not $found )
	{
		$null = Invoke-Native -FilePath 'gh' -Arguments ( @(
			'release', 'create', $Tag, '--draft', '--verify-tag', '--title', $title, '--notes', $notes ) +
			( $Prerelease ? @( '--prerelease' ) : @() ) + $paths )

		return
	}

	$null = Invoke-Native -FilePath 'gh' -Arguments @(
		'release', 'edit', $Tag, '--title', $title, '--notes', $notes, "--prerelease=$( $Prerelease ? 'true' : 'false' )" )

	foreach( $asset in @( $found | ForEach-Object { $_.assets } | Where-Object { $_ -and $files.Name -notcontains $_ } ) )
	{
		$null = Invoke-Native -FilePath 'gh' -Arguments @( 'release', 'delete-asset', $Tag, $asset, '--yes' )
	}

	$null = Invoke-Native -FilePath 'gh' -Arguments ( @( 'release', 'upload', $Tag, '--clobber' ) + $paths )
}

switch( $Stage )
{
	# See the header. Every check that can fail a tag runs here, before anything is built.
	'identify'
	{
		Assert-PluginVersion
		$identity = Resolve-BuildIdentity -Ref $Ref

		if( $identity.release )
		{
			Assert-PublishingVariables -Tag $identity.tag
			Assert-OnMain -Tag $identity.tag
			Assert-ReleaseNotPublished -Tag $identity.tag

			if( $identity.prerelease )
			{
				Assert-PreReleaseAllowed -BaseVersion ( Get-ProjectVersion )
			}
			else
			{
				Assert-VersionUnpublished -Version $identity.version
			}
		}

		Write-StageOutputs $identity
	}

	# The completion gate (CLAUDE.md): the plugin and package versions agree, the solution builds without
	# warnings, then the tests pass, the Postgres ones against a Testcontainers container (Docker
	# required). The solution is built at the version the pack stage packs, and the tests run on that
	# build (--no-build), so the packages hold exactly what the tests ran. The record of an earlier build
	# is removed first, so a failed build or test run leaves nothing to pack.
	'test'
	{
		Assert-PluginVersion
		$requested = Resolve-RequestedVersion
		$buildVersion = $requested ? $requested : "$( Get-ProjectVersion )-dev.$( Get-BuildStamp )"
		$commit = Get-Commit

		# Changes that are not committed (untracked files included; ignored ones, such as bin/ and
		# artifacts/, excluded) would be built without the commit saying so. See the header.
		$changes = Invoke-Native -FilePath 'git' -Capture -ReadOnly -Arguments @( '-C', $script:RepoRoot, 'status', '--porcelain' )
		$dirty = [bool] $changes

		if( $dirty )
		{
			if( $env:GITHUB_ACTIONS -eq 'true' )
			{
				throw "the working tree differs from commit $( $commit ):`n$changes"
			}

			Write-Annotation -Title 'Uncommitted changes' -Message (
				"the build of $buildVersion includes changes that commit $commit does not hold; its packages are for local use only" )
		}

		if( Test-Path -LiteralPath $script:BuildRecord )
		{
			Remove-Item -Force -LiteralPath $script:BuildRecord
		}

		$versionArguments = @( "-p:Version=$buildVersion" ) + $script:BuildArguments

		Invoke-Native -FilePath 'dotnet' -Arguments ( @( 'build', $script:Solution, '-warnaserror' ) + $versionArguments )
		Invoke-Native -FilePath 'dotnet' -Arguments ( @( 'test', $script:TestProject, '--no-build' ) + $versionArguments )

		$null = New-Item -ItemType Directory -Force -Path $artifacts
		[ordered]@{ version = $buildVersion; schemaRelease = [bool] $SchemaRelease; commit = $commit; dirty = $dirty } |
			ConvertTo-Json | Set-Content -LiteralPath $script:BuildRecord

		Write-Host "tested build of $buildVersion (SchemaRelease $( [bool] $SchemaRelease ), commit $commit) recorded in $script:BuildRecord"
	}

	# Every packable project at the tested build's version, with symbol packages (Directory.Build.props
	# sets IncludeSymbols), from the test stage's build output (--no-build). The other Pug.Scheduling
	# packages become exact-version dependencies (Directory.Build.targets), so the version passed here is
	# also the version every dependency names. With -SchemaRelease the provider packages refuse unreleased
	# schema steps (src/SchemaReleaseGuard.targets), which runs at pack time, build or not.
	'pack'
	{
		$record = Read-BuildRecord
		$requested = Resolve-RequestedVersion
		$packVersion = $requested ? $requested : $record.version

		if( $packVersion -ne $record.version )
		{
			throw "the tested build is of version $( $record.version ), not $packVersion; pack with the version arguments the test stage was given, or run -Stage test again"
		}

		if( [bool] $SchemaRelease -ne [bool] $record.schemaRelease )
		{
			throw "the tested build was $( $record.schemaRelease ? '' : 'not ' )built with -SchemaRelease; pack $( $record.schemaRelease ? 'with' : 'without' ) it, or run -Stage test again"
		}

		Assert-RecordedCommit $record

		if( $record.dirty )
		{
			Write-Annotation -Title 'Uncommitted changes' -Message (
				"the tested build of $packVersion included changes that commit $( $record.commit ) does not hold; its packages are for local use only" )
		}

		if( Test-Path $dist )
		{
			Remove-Item -Recurse -Force $dist
		}

		Invoke-Native -FilePath 'dotnet' -Arguments ( @(
			'pack', $script:Solution, '--no-build', '-warnaserror', '-o', $dist, "-p:Version=$packVersion" ) + $script:BuildArguments )

		Assert-PackedPackages -Expected $packVersion
		Assert-PackedAssemblies -Expected $packVersion -Commit $record.commit
	}

	# The SQL files for database administrators, from the tested build of build/Pug.Scheduling.SchemaFiles
	# (--no-build), named after the tested version. Only a release build makes them: its tests have refused
	# unreleased plans and a schema release newer than the version.
	'schema-files'
	{
		$record = Read-BuildRecord

		if( -not $record.schemaRelease )
		{
			throw 'the SQL files for database administrators come only from a release build; run -Stage test -SchemaRelease, then -Stage pack -SchemaRelease, first'
		}

		Assert-RecordedCommit $record

		if( -not ( Test-Path $dist ) )
		{
			throw "$dist does not exist; run -Stage pack first, which empties it"
		}

		Invoke-Native -FilePath 'dotnet' -Arguments @(
			'run', '--no-build', '-c', 'Release', '--project', $script:SchemaFilesProject, '--', $dist, $record.version )
	}

	'checksums'
	{
		$sums = Get-ChildItem -File -Path $dist |
			Where-Object Name -ne 'SHA256SUMS' |
			Sort-Object Name |
			ForEach-Object { "$( ( Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName ).Hash.ToLowerInvariant() )  $( $_.Name )" }

		[IO.File]::WriteAllText( ( Join-Path $dist 'SHA256SUMS' ), ( $sums -join "`n" ) + "`n" )
		Write-Host "wrote $( Join-Path $dist 'SHA256SUMS' ) covering $( @( $sums ).Count ) files"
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
		$toNuGetOrg = $Source -eq $script:NuGetOrg

		# nuget.org keeps every version for good (it only unlists one), so it takes only what a tag builds
		if( $toNuGetOrg -and $packageVersion -ne $release -and $packageVersion -notmatch '^\d+\.\d+\.\d+-pre\.\d+$' )
		{
			throw "nuget.org takes only the versions a tag builds, X.Y.Z and X.Y.Z-pre.<stamp>; $packageVersion is a development or preview build. Push it to another feed with -Source, or release it through a tag (RELEASING.md)"
		}

		if( $packageVersion -ne $release )
		{
			$published = Get-PublishedVersions $ProbePackage

			if( $published -contains $release )
			{
				$message = "$ProbePackage $release is already released on nuget.org, so the pre-release $packageVersion would sort before it. " +
						   "Bump <Version> in Directory.Build.props on develop past $release."

				# a pre-release tag's run must not go on to claim, in its draft, packages it did not push
				if( $toNuGetOrg )
				{
					throw $message
				}

				Write-Annotation -Title 'Packages not pushed' -Message $message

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

	'release'
	{
		Publish-GitHubRelease
	}
}
