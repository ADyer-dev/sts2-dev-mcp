"""unit tests for dll selection and staleness warning in call-tool.py."""
import importlib.util, os, tempfile, unittest

HERE = os.path.dirname(os.path.abspath(__file__))


def load():
    """imports call-tool.py (hyphenated name) as a module."""
    spec = importlib.util.spec_from_file_location('call_tool', os.path.join(HERE, 'call-tool.py'))
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def touch(path, mtime):
    """creates a file (and parents) and sets its mtime."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w') as f:
        f.write('x')
    os.utime(path, (mtime, mtime))


class CallToolTests(unittest.TestCase):
    def setUp(self):
        self.ct = load()
        self.tmp = tempfile.TemporaryDirectory()
        self.root = self.tmp.name
        self.debug = os.path.join(self.root, 'bin', 'Debug', 'net9.0', 'Sts2DevMcp.dll')
        self.release = os.path.join(self.root, 'bin', 'Release', 'net9.0', 'Sts2DevMcp.dll')

    def tearDown(self):
        self.tmp.cleanup()

    def test_newest_wins(self):
        touch(self.debug, 2000); touch(self.release, 1000)
        self.assertEqual(self.ct.pick_dll(self.root), self.debug)
        touch(self.release, 3000)
        self.assertEqual(self.ct.pick_dll(self.root), self.release)

    def test_only_one_exists(self):
        touch(self.release, 1000)
        self.assertEqual(self.ct.pick_dll(self.root), self.release)

    def test_override_wins(self):
        touch(self.debug, 2000)
        self.assertEqual(self.ct.pick_dll(self.root, override='custom.dll'), 'custom.dll')

    def test_none_errors_with_build_command(self):
        with self.assertRaises(FileNotFoundError) as cm:
            self.ct.pick_dll(self.root)
        self.assertIn('dotnet build', str(cm.exception))

    def test_stale_warns(self):
        touch(self.debug, 1000)
        touch(os.path.join(self.root, 'src', 'Tools', 'A.cs'), 2000)
        msg = self.ct.staleness_warning(self.root, self.debug)
        self.assertIsNotNone(msg)
        self.assertIn('dotnet build', msg)

    def test_warning_names_chosen_config(self):
        touch(self.release, 1000)
        touch(os.path.join(self.root, 'src', 'A.cs'), 2000)
        self.assertIn('-c Release', self.ct.staleness_warning(self.root, self.release))
        touch(self.debug, 1000)
        self.assertIn('-c Debug', self.ct.staleness_warning(self.root, self.debug))

    def test_stale_from_bridge_core_and_csproj(self):
        touch(self.debug, 1000)
        touch(os.path.join(self.root, 'bridge', 'Sts2DevBridge.Core', 'B.cs'), 2000)
        self.assertIsNotNone(self.ct.staleness_warning(self.root, self.debug))
        touch(os.path.join(self.root, 'bridge', 'Sts2DevBridge.Core', 'B.cs'), 500)
        touch(os.path.join(self.root, 'Sts2DevMcp.csproj'), 3000)
        self.assertIsNotNone(self.ct.staleness_warning(self.root, self.debug))

    def test_fresh_no_warning(self):
        touch(os.path.join(self.root, 'src', 'A.cs'), 1000)
        touch(os.path.join(self.root, 'Program.cs'), 1000)
        touch(self.debug, 2000)
        self.assertIsNone(self.ct.staleness_warning(self.root, self.debug))

    def test_ignores_bin_obj_worktrees(self):
        touch(self.debug, 1000)
        touch(os.path.join(self.root, 'worktrees', 'x', 'src', 'A.cs'), 5000)
        touch(os.path.join(self.root, 'obj', 'A.cs'), 5000)
        self.assertIsNone(self.ct.staleness_warning(self.root, self.debug))


if __name__ == '__main__':
    unittest.main()
