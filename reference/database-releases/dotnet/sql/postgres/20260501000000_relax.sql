DROP INDEX app.ux_item_code;
ALTER TABLE app.item ALTER COLUMN code TYPE varchar(8);
ALTER TABLE app.item ALTER COLUMN code DROP NOT NULL;
CREATE UNIQUE INDEX ux_item_number ON app.item (number);
