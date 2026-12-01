-- Database niftysignal, as postgres, after the schema script.
\set ON_ERROR_STOP on
GRANT SELECT ON instruments, ticks TO nse_observer, nse_execution;
-- the Execution market-data integrity gate reads the Host's recorded disconnections; without this its integrity stays unknown and paper entries stay blocked
GRANT SELECT ("Id", "StartedAt", "EndedAt") ON data_gaps TO nse_execution;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO nse_dashboard;
GRANT INSERT, UPDATE ON flattrade_session, instruments, kill_switch_state TO nse_dashboard;
ALTER DEFAULT PRIVILEGES FOR ROLE nse_host IN SCHEMA public GRANT SELECT ON TABLES TO nse_dashboard;
