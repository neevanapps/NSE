#!/usr/bin/env python
"""PreToolUse guard for a locked research cycle (fail-closed, default-deny).

Active only while guard/ACTIVE.json exists and has not expired. While active, the agent may:
  * run ONLY `python tools/NiftyResearch/nifty_research.py <inspect-dataset|inspect-metrics|register|evaluate|report> ...` (no shell metacharacters)
  * read an explicit allowlist of docs, tool files, Development data, ledger and launch records
  * write spec/report files only under launch/c01/
Everything else (other shell use, databases, other directories, sub-agents, browsers, terminals) is denied.
This is a harness-level control, not an OS sandbox; ACL denies on the sealed locations are the second layer.
"""
import datetime as dt, json, os, posixpath, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
ACTIVE = os.path.join(HERE, "ACTIVE.json")
LOG = os.path.join(HERE, "guard_decisions.log")
NSE = "d:/projects/nse"
HOME = "d:/projects/research-data/nifty_research_v1"
DOCS_OK = {"nse_edge_discovery_mandate.md", "backtest_rules.md", "metric_evaluation_playbook.md", "market_summary_metrics.md", "agent_feed.md",
           "volume_bar_metrics_guide.md", "volume_bar_findings.md", "price_based_findings.md", "reversal_analysis.md", "score_candidates.md",
           "option_cvd_methodology_review.md", "volumecandle_0dte_findings.md", "spot_atm_contract.md", "child_table_schema.md"}
READ_PREFIXES = [f"{NSE}/tools/niftyresearch/", f"{NSE}/.claude/skills/nse-edge-discovery/", f"{HOME}/dev/", f"{HOME}/ledger/", f"{HOME}/launch/"]
READ_FILES = {f"{HOME}/readme.md", f"{HOME}/policy.json", f"{HOME}/version"}
WRITE_PREFIX = f"{HOME}/launch/c01/"
HARD_DENY = ("sealed", "provenance", "nifty_dataset_v2", "oos-export", "fixedq-out", "/guard/", "settings.json", "settings.local.json", "pgpass", "appsettings", "/.git/", "transcript", "/.claude/projects")
TOOL_OK = {"Skill", "ToolSearch"}
SHELL_OK = re.compile(r"^(?:PYTHONUTF8=1 )?(?:rtk )?python3? \"?(?:d:/projects/nse/)?tools/niftyresearch/nifty_research\.py\"? "
                      r"(?P<sub>inspect-dataset|inspect-metrics|register|evaluate|report)(?P<args>(?: [A-Za-z0-9_.:/@=\-]+)*)$", re.I)
META = re.compile(r"[;&|<>`$()\n\r{}\\]")


def norm(p):
    p = str(p).replace("\\", "/").strip().strip('"').strip("'")
    p = re.sub(r"^/+([a-zA-Z])/", r"\1:/", p)
    p = re.sub(r"^//([a-zA-Z])/", r"\1:/", p)
    return posixpath.normpath(p).lower()


def deny(msg):
    try:
        with open(LOG, "a", encoding="utf-8") as f:
            f.write(f"{dt.datetime.now(dt.timezone.utc).isoformat(timespec='seconds')} DENY {msg}\n")
    except OSError:
        pass
    sys.stderr.write(f"RESEARCH GUARD (cycle C01 locked): {msg}\n")
    sys.exit(2)


def active():
    if os.environ.get("NR_GUARD_FORCE") == "1":  # test hook only; the agent cannot set environment variables through the guarded shell
        return True
    if not os.path.isfile(ACTIVE):
        return False
    try:
        with open(ACTIVE, encoding="utf-8") as f:
            exp = dt.datetime.fromisoformat(json.load(f)["expires_utc"])
        return dt.datetime.now(dt.timezone.utc) < exp
    except Exception:
        return True  # unreadable lock => stay locked


def readable(p):
    n = norm(p)
    if any(x in n for x in HARD_DENY):
        return False
    if n in READ_FILES or any(n.startswith(x) for x in READ_PREFIXES):
        return True
    if posixpath.dirname(n) == f"{NSE}/docs" and posixpath.basename(n) in DOCS_OK:
        return True
    return n.startswith(NSE + "/niftysignal.") and n.endswith(".cs") and "/.claude/" not in n


def writable(p):
    n = norm(p)
    return n.startswith(WRITE_PREFIX) and ".." not in str(p)


def main():
    if not active():
        return 0
    try:
        data = json.load(sys.stdin)
        tool, ti = data.get("tool_name", ""), data.get("tool_input", {}) or {}
    except Exception as e:
        deny(f"unparseable hook input ({e})")
    if tool in TOOL_OK or tool.startswith("mcp__ccd_turn__"):
        return 0
    if tool == "Read":
        if readable(ti.get("file_path", "")):
            return 0
        deny(f"Read not permitted: {ti.get('file_path')}")
    if tool in ("Glob", "Grep"):
        p = ti.get("path")
        if p and (readable(p) or readable(p.rstrip("/\\") + "/x")):
            return 0
        deny(f"{tool} needs an explicit allowed path (got {p!r})")
    if tool in ("Write", "Edit"):
        if writable(ti.get("file_path", "")):
            return 0
        deny(f"{tool} only allowed under launch/c01/ (got {ti.get('file_path')})")
    if tool == "Bash":
        cmd = ti.get("command", "").strip()
        m = SHELL_OK.match(cmd)
        if m and not META.search(cmd):
            for a in m.group("args").split():
                if "/" in a or "\\" in a or "." in a[:2]:
                    n = norm(a)
                    if not (readable(a) or n.startswith(WRITE_PREFIX) or n.startswith("tools/niftyresearch/")):
                        deny(f"argument path not permitted: {a}")
            return 0
        deny("shell commands other than the NiftyResearch CLI are disabled for this cycle")
    deny(f"tool {tool} is disabled for this cycle")


if __name__ == "__main__":
    try:
        sys.exit(main())
    except SystemExit:
        raise
    except Exception as e:
        if active():
            deny(f"guard error, failing closed: {e}")
        sys.exit(0)
