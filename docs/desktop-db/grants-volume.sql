-- Database niftysignal_volume_bars, as postgres, after the schema script.
\set ON_ERROR_STOP on
GRANT SELECT ON ALL TABLES IN SCHEMA public TO nse_dashboard;
ALTER DEFAULT PRIVILEGES FOR ROLE nse_host IN SCHEMA public GRANT SELECT ON TABLES TO nse_dashboard;
