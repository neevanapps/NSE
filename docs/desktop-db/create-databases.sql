-- Run once on the NEW 5433 instance as postgres. No passwords here: set them afterwards with \password.
\set ON_ERROR_STOP on
CREATE ROLE nse_host LOGIN;
CREATE ROLE nse_observer LOGIN;
CREATE ROLE nse_execution LOGIN;
CREATE ROLE nse_dashboard LOGIN;
CREATE DATABASE niftysignal OWNER nse_host;
CREATE DATABASE niftysignal_volume_bars OWNER nse_host;
CREATE DATABASE niftysignal_adaptive_observer OWNER nse_observer;
CREATE DATABASE niftysignal_trading OWNER postgres;
