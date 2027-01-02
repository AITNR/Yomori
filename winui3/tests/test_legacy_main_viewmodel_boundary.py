from pathlib import Path
import re
import unittest


ROOT = Path(__file__).resolve().parents[1]
APP_ROOT = ROOT / "src" / "Yomori.App"
VIEWMODEL_ROOT = APP_ROOT / "ViewModels"


class LegacyMainViewModelBoundaryTests(unittest.TestCase):
    def test_old_viewmodel_does_not_read_app_mcp_server(self):
        sources = sorted(VIEWMODEL_ROOT.glob("MainViewModel*.cs"))
        self.assertTrue(sources)
        references = []
        for source in sources:
            text = source.read_text(encoding="utf-8")
            references.extend(
                (source.name, line_number, line)
                for line_number, line in enumerate(text.splitlines(), 1)
                if re.search(r"\bApp\s*\.\s*McpServer\b", line)
            )
        self.assertEqual([], references)

    def test_mcp_runtime_is_optional_legacy_injection(self):
        vm = (VIEWMODEL_ROOT / "MainViewModel.cs").read_text(encoding="utf-8")
        mcp = (VIEWMODEL_ROOT / "MainViewModel.McpConfiguration.cs").read_text(encoding="utf-8")
        self.assertIn("YomoriMcpServer? mcpServer = null", vm)
        self.assertIn("_mcpServer = mcpServer;", vm)
        self.assertNotIn("App.McpServer", vm)
        self.assertNotIn("App.McpServer", mcp)
        self.assertGreaterEqual(mcp.count("_mcpServer"), 4)

    def test_current_app_does_not_construct_old_viewmodel(self):
        app = (APP_ROOT / "App.xaml.cs").read_text(encoding="utf-8")
        self.assertNotIn("new MainViewModel", app)
        self.assertIn("new HostSession", app)
        self.assertIn("new HostPageModels", app)


if __name__ == "__main__":
    unittest.main()
