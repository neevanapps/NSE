-- Database niftysignal_adaptive_observer, as postgres, after the schema script.
\set ON_ERROR_STOP on
GRANT SELECT ON ALL TABLES IN SCHEMA public TO nse_execution, nse_dashboard;
GRANT INSERT, UPDATE ON adaptive_screenshot_jobs TO nse_dashboard;
ALTER DEFAULT PRIVILEGES FOR ROLE nse_observer IN SCHEMA public GRANT SELECT ON TABLES TO nse_execution, nse_dashboard;
