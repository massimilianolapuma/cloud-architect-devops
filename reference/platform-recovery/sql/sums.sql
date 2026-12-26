-- Rows and checksum of the tenant's table, run as the tenant.
SELECT count(*) || ' ' || md5(string_agg(id || body, '' ORDER BY id)) FROM orders;
