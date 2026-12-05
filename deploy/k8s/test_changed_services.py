import contextlib
import io
import tempfile
import unittest
from pathlib import Path

import changed_services as cs

ALL = {"gateway", "identity", "catalog", "inventory", "launch", "order", "payment", "fulfillment", "notification"}


class ServicesToBuild(unittest.TestCase):
    def test_changes_since_deployed_sha(self):
        got = cs.services_to_build(["src/Order/Bloom.Order/X.cs", "src/Catalog/Bloom.Catalog/Y.cs"], "abc")
        self.assertEqual(got, ({"order", "catalog"}, False))

    def test_shared_rebuilds_all(self):
        self.assertEqual(cs.services_to_build(["src/Shared/Bloom.Shared/Z.cs"], "abc"), (ALL, True))

    def test_build_wide_files_rebuild_all(self):
        # Migration bundles are built from the same sources and Dockerfile, so rebuilding all also reruns migrate (idempotent).
        for path in ("Directory.Build.props", "Directory.Packages.props", "global.json", "deploy/docker/Dockerfile", "deploy/docker/migrate.sh"):
            self.assertEqual(cs.services_to_build([path], "abc"), (ALL, True), path)

    def test_migration_flag(self):
        got = cs.services_to_build(["src/Order/Bloom.Order/Migrations/2026_X.cs"], "abc")
        self.assertEqual(got, ({"order"}, True))

    def test_no_deployed_sha_builds_all(self):
        self.assertEqual(cs.services_to_build([], None), (ALL, True))
        self.assertEqual(cs.services_to_build([], ""), (ALL, True))

    def test_docs_only_builds_nothing(self):
        self.assertEqual(cs.services_to_build(["doc/README.md", "deploy/k8s/base/namespace.yaml"], "abc"), (set(), False))


class Placeholders(unittest.TestCase):
    def tree(self, marked):
        root = Path(tempfile.mkdtemp())
        self.addCleanup(lambda: __import__("shutil").rmtree(root))
        (root / "a.yaml").write_text('metadata:\n  annotations:\n    bloom.dev/placeholder: "true"\n' if marked else "metadata: {}\n")
        (root / "b.yaml").write_text("metadata: {}\n")
        return root

    def test_placeholder_blocks_deploy(self):
        root = self.tree(True)
        self.assertEqual(cs.placeholder_files(root), [root / "a.yaml"])
        with contextlib.redirect_stderr(io.StringIO()) as err, contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(cs.main(["--check-placeholders", str(root)]), 1)
        self.assertIn("a.yaml", err.getvalue())

    def test_sealed_tree_passes(self):
        root = self.tree(False)
        self.assertEqual(cs.placeholder_files(root), [])
        self.assertEqual(cs.main(["--check-placeholders", str(root)]), 0)


if __name__ == "__main__":
    unittest.main()
