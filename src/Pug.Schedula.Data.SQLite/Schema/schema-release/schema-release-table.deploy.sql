create table schedulingSchema(
	identifier integer not null primary key check ( identifier = 1 ),
	release text not null
);
