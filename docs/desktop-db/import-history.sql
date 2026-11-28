-- New production database niftysignal on 5433, after the schema script. All or nothing.
-- HEADER MATCH fails if the source column names or order differ from the new schema: stop, do not force it.
\set ON_ERROR_STOP on
BEGIN;
DO $$ BEGIN IF EXISTS (SELECT 1 FROM instruments) OR EXISTS (SELECT 1 FROM ticks) OR EXISTS (SELECT 1 FROM score_snapshots) THEN RAISE EXCEPTION 'target tables are not empty'; END IF; END $$;
\copy instruments FROM 'D:/NiftySignal/deployment/history/instruments.csv' WITH (FORMAT csv, HEADER match)
\copy ticks FROM 'D:/NiftySignal/deployment/history/ticks.csv' WITH (FORMAT csv, HEADER match)
\copy score_snapshots FROM 'D:/NiftySignal/deployment/history/score_snapshots.csv' WITH (FORMAT csv, HEADER match)
SELECT setval(pg_get_serial_sequence('instruments','Id'), (SELECT max("Id") FROM instruments));
SELECT setval(pg_get_serial_sequence('ticks','Id'), (SELECT max("Id") FROM ticks));
SELECT setval(pg_get_serial_sequence('score_snapshots','Id'), (SELECT max("Id") FROM score_snapshots));
COMMIT;
ANALYZE instruments;
ANALYZE ticks;
ANALYZE score_snapshots;
