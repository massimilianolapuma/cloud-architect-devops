-- "The tenant's name belongs to the database marked `restored`" (or `damaged`, the way back). A target, not
-- an exchange: run again it ends in the same state. Run in the database postgres:
--   psql -v live=tenant_acme -v inc=inc42 -v want=restored
-- `switched` is said before the commit; what counts is the last line, read afterwards.
\set ON_ERROR_STOP on
BEGIN;
SELECT set_config('rec.live', :'live', true), set_config('rec.inc', :'inc', true), set_config('rec.want', :'want', true) \g /dev/null
SELECT pg_advisory_xact_lock(hashtext('tenant name ' || :'live')) \g /dev/null
DO $$
DECLARE
  live text := current_setting('rec.live'); inc text := current_setting('rec.inc'); want text := current_setting('rec.want');
  other text := CASE want WHEN 'restored' THEN 'damaged' WHEN 'damaged' THEN 'restored' END;
  mark text; src text; n int;
BEGIN
  IF other IS NULL THEN RAISE EXCEPTION 'REFUSED: want is restored or damaged, not %', want; END IF;
  SELECT shobj_description(oid, 'pg_database') INTO mark FROM pg_database WHERE datname = live;
  IF NOT FOUND THEN RAISE EXCEPTION 'REFUSED: there is no database %', live; END IF;
  SELECT count(*), min(datname) INTO n, src FROM pg_database
    WHERE split_part(coalesce(shobj_description(oid, 'pg_database'), ''), ' ', 1) = inc
      AND split_part(shobj_description(oid, 'pg_database'), ' ', 2) = want
      AND datname IN (live, live || '__restored_' || inc, live || '__damaged_' || inc);
  IF n <> 1 THEN RAISE EXCEPTION 'REFUSED: expected one database marked "% %", found %', inc, want, n; END IF;
  IF src = live THEN RAISE NOTICE 'the name is there already: nothing to do'; RETURN; END IF;
  EXECUTE format('ALTER DATABASE %I RENAME TO %I', live, live || '__' || other || '_' || inc);
  EXECUTE format('ALTER DATABASE %I RENAME TO %I', src, live);
  -- An unmarked database, or one that an earlier incident restored, becomes this incident's damaged one.
  IF want = 'restored' THEN EXECUTE format('COMMENT ON DATABASE %I IS %L', live || '__damaged_' || inc, inc || ' damaged'); END IF;
  RAISE NOTICE 'switched';
END $$;
COMMIT;
SELECT 'the name opens: ' || shobj_description(oid, 'pg_database') FROM pg_database WHERE datname = :'live';
