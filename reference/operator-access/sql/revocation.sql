SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = '{{name}}';
REVOKE __GROUP_ROLE__ FROM "{{name}}";
DROP ROLE IF EXISTS "{{name}}";
