"""Guard decisions (offline). Exit code 2 = denied, 0 = allowed."""
import json, os, subprocess, sys, unittest

G = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "guard", "pretool_guard.py")
H = "D:/Projects/Research-data/nifty_research_v1"
CLI = "python D:/Projects/NSE/tools/NiftyResearch/nifty_research.py"


def run(tool, **ti):
    env = dict(os.environ, NR_GUARD_FORCE="1")
    r = subprocess.run([sys.executable, G], input=json.dumps({"tool_name": tool, "tool_input": ti}), capture_output=True, text=True, env=env)
    return r.returncode


class GuardTests(unittest.TestCase):
    def test_denied(self):
        for tool, ti in [
            ("Read", {"file_path": f"{H}/sealed/manifest_full.json"}), ("Read", {"file_path": f"{H}/provenance/pg.sh"}),
            ("Read", {"file_path": "D:/Projects/Research-data/nifty_dataset_v2/days/2026-10-05/x.csv"}),
            ("Read", {"file_path": f"{H}/dev/../sealed/manifest_full.json"}), ("Read", {"file_path": "/d/Projects/NSE/docs/ADAPTIVE_LIVE_PERFORMANCE_2026-10-08.md"}),
            ("Read", {"file_path": "C:/Users/user/.claude/projects/x/y.jsonl"}), ("Read", {"file_path": "C:/Users/user/AppData/Roaming/postgresql/pgpass.conf"}),
            ("Read", {"file_path": "D:/Projects/NSE/NiftySignal.Host/appsettings.Local.json"}),
            ("Grep", {"pattern": "x"}), ("Grep", {"pattern": "x", "path": f"{H}/sealed"}), ("Glob", {"pattern": "*", "path": "D:/Projects"}),
            ("Write", {"file_path": f"{H}/dev/manifest_dev.json", "content": ""}), ("Edit", {"file_path": "D:/Projects/NSE/tools/NiftyResearch/guard/pretool_guard.py"}),
            ("Write", {"file_path": f"{H}/launch/c01/../ACTIVE.json", "content": ""}),
            ("Bash", {"command": "psql -h localhost -U postgres -c 'select 1'"}), ("Bash", {"command": "cat D:/Projects/Research-data/nifty_research_v1/sealed/manifest_full.json"}),
            ("Bash", {"command": f"{CLI} report; cat /etc/passwd"}), ("Bash", {"command": f"{CLI} report | head"}), ("Bash", {"command": f"{CLI} init-cycle C02"}),
            ("Bash", {"command": f"{CLI} register D:/Projects/Research-data/nifty_research_v1/sealed/x.json"}), ("Bash", {"command": "python -c \"print(1)\""}),
            ("PowerShell", {"command": "Get-Content x"}), ("Agent", {"prompt": "x"}), ("mcp__Claude_Browser__navigate", {"url": "file:///d:/"}),
            ("mcp__terminal__run_in_terminal", {"command": "ls"}),
        ]:
            self.assertEqual(run(tool, **ti), 2, (tool, ti))

    def test_allowed(self):
        for tool, ti in [
            ("Read", {"file_path": f"{H}/dev/manifest_dev.json"}), ("Read", {"file_path": "D:/Projects/NSE/docs/NSE_EDGE_DISCOVERY_MANDATE.md"}),
            ("Read", {"file_path": f"{H}/ledger/hypotheses.jsonl"}), ("Glob", {"pattern": "*.csv", "path": f"{H}/dev/bars_wide"}),
            ("Grep", {"pattern": "delta", "path": f"{H}/dev/metric_dictionary.csv"}), ("Write", {"file_path": f"{H}/launch/c01/specs/H-C01-01.json", "content": "{}"}),
            ("Bash", {"command": f"{CLI} inspect-dataset"}), ("Bash", {"command": f"PYTHONUTF8=1 {CLI} evaluate H-C01-01"}),
            ("Bash", {"command": f"{CLI} register {H}/launch/c01/specs/H-C01-01.json"}), ("Bash", {"command": f"{CLI} evaluate H-C01-01 --reproduce"}),
            ("Skill", {"skill": "nse-edge-discovery"}), ("mcp__ccd_turn__update_plan", {}),
        ]:
            self.assertEqual(run(tool, **ti), 0, (tool, ti))

    def test_inactive_allows_everything(self):
        env = {k: v for k, v in os.environ.items() if k != "NR_GUARD_FORCE"}
        r = subprocess.run([sys.executable, G], input=json.dumps({"tool_name": "Bash", "tool_input": {"command": "ls"}}), capture_output=True, text=True, env=env)
        self.assertEqual(r.returncode, 0)

    def test_garbage_input_fails_closed_when_active(self):
        env = dict(os.environ, NR_GUARD_FORCE="1")
        self.assertEqual(subprocess.run([sys.executable, G], input="not json", capture_output=True, text=True, env=env).returncode, 2)


if __name__ == "__main__":
    unittest.main()
