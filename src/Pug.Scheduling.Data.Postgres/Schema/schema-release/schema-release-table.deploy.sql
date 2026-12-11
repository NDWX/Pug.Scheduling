create table schedulingSchema(
	identifier integer not null primary key check ( identifier = 1 ),
	release character varying not null
);
