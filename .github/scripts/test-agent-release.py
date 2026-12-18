import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("agent-release.py")
MARKETPLACE = Path(".github/plugin/marketplace.json")


class AgentReleaseTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.fixture = Path(directory.name)
        for path in (MARKETPLACE, "plugin.json", "mcp.json", "src/Console/.mcp/server.json",
                     "src/Console/PodcastMetadataGenerator.Console.csproj", "README.md"):
            target = self.fixture / path
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / path, target)
        (self.fixture / MARKETPLACE).write_text('{"name":"outrokit","plugins":[]}', encoding="utf-8")

    def run_script(self, *args, succeeds=True):
        result = subprocess.run([sys.executable, str(SCRIPT), *args], cwd=self.fixture, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0 if succeeds else 1, result.stdout + result.stderr)

    def test_release_refuses_an_unstamped_launcher(self):
        self.run_script("stamp", "91.2.3")
        self.run_script("check", "91.2.3")
        launch = self.fixture / "mcp.json"
        launch.write_text(launch.read_text(encoding="utf-8").replace("OutroKit@91.2.3", "OutroKit@91.2.2"), encoding="utf-8")
        self.run_script("check", "91.2.3", succeeds=False)

    def test_marketplace_bootstrap_promotes_only_stable_versions_and_does_not_roll_back(self):
        first, second = "a" * 40, "b" * 40
        self.run_script("promote", "1.2.1-rc.1", "v1.2.1-rc.1", first, succeeds=False)
        self.run_script("promote", "1.2.1", "v1.2.1", first)
        self.run_script("promote", "1.2.2", "v1.2.2", second)
        self.run_script("promote", "1.2.1", "v1.2.1", first)
        self.run_script("promote", "1.2.2", "v1.2.2", first, succeeds=False)
        (entry,) = json.loads((self.fixture / MARKETPLACE).read_text(encoding="utf-8"))["plugins"]
        self.assertEqual((entry["version"], entry["source"]["ref"], entry["source"]["sha"]), ("1.2.2", "v1.2.2", second))


if __name__ == "__main__":
    unittest.main()
