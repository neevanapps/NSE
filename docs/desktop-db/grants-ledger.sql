-- Database niftysignal_trading, as postgres, after pev2-schema.idempotent.sql.
\set ON_ERROR_STOP on
GRANT USAGE ON SCHEMA pev2 TO nse_execution, nse_dashboard;
GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA pev2 TO nse_execution;
GRANT SELECT ON ALL TABLES IN SCHEMA pev2 TO nse_dashboard;
