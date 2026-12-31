DROP INDEX CONCURRENTLY IF EXISTS app.ix_item_label;
CREATE INDEX CONCURRENTLY ix_item_label ON app.item (label);
