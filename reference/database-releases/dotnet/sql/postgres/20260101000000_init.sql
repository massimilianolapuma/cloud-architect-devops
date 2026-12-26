DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'app') THEN
        CREATE SCHEMA app;
    END IF;
END $EF$;
CREATE TABLE app.item (
    id bigint NOT NULL,
    label character varying(200),
    code varchar(8) NOT NULL,
    status varchar(20) NOT NULL DEFAULT 'active',
    CONSTRAINT pk_item PRIMARY KEY (id)
);
CREATE UNIQUE INDEX ux_item_code ON app.item (code);
