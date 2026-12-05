import contextlib
import io
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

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


class UntaggedImages(unittest.TestCase):
    """A manual `kubectl apply -k` resets every image to the bare placeholder name; CI must rebuild what runs untagged (no tag to keep)."""
    TAGGED = "ghcr.io/o/bloom-{}:abc123"

    def images(self, **over):
        return {s: over.get(s, self.TAGGED.format(s)) for s in ALL}

    def test_parse_images_keeps_api_deployments(self):
        text = "gateway-api bloom-gateway\ngateway-worker bloom-gateway\ngrafana grafana/grafana:12\norder-api ghcr.io/o/bloom-order:abc\n"
        self.assertEqual(cs.parse_images(text), {"gateway": "bloom-gateway", "order": "ghcr.io/o/bloom-order:abc"})

    def test_untagged_service_is_built_even_if_unchanged(self):
        got = cs.services_to_build(["doc/README.md"], "abc", self.images(order="bloom-order", launch="registry:5000/bloom-launch"))
        self.assertEqual(got, ({"order", "launch"}, False))

    def test_a_port_in_the_registry_is_not_a_tag(self):
        self.assertEqual(cs.services_to_build([], "abc", self.images(order="localhost:5000/bloom-order"))[0], {"order"})

    def test_missing_deployment_is_built(self):
        images = self.images()
        del images["payment"]
        self.assertEqual(cs.services_to_build([], "abc", images)[0], {"payment"})

    def test_all_tagged_changes_nothing(self):
        self.assertEqual(cs.services_to_build(["src/Order/Bloom.Order/X.cs"], "abc", self.images()), ({"order"}, False))

    def test_no_image_list_means_no_extra_builds(self):
        self.assertEqual(cs.services_to_build([], "abc", None), (set(), False))


class Ancestry(unittest.TestCase):
    """Out-of-order ci completions must not roll production back (a deploy of an older commit than the one running)."""

    def git(self, *args):
        return subprocess.run(["git", "-C", str(self.repo), *args], check=True, capture_output=True, text=True).stdout.strip()

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.repo = Path(tmp.name)
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.email", "t@example.com")
        self.git("config", "user.name", "t")
        self.shas = []
        for n in range(3):
            self.git("commit", "-q", "--allow-empty", "-m", f"c{n}")
            self.shas.append(self.git("rev-parse", "HEAD"))

    def test_older_head_than_deployed_is_stale(self):
        old, _, new = self.shas
        self.assertTrue(cs.is_stale(new, old, self.repo))

    def test_newer_or_same_head_is_not_stale(self):
        old, _, new = self.shas
        self.assertFalse(cs.is_stale(old, new, self.repo))
        self.assertFalse(cs.is_stale(new, new, self.repo))

    def test_first_deploy_and_unknown_sha_are_not_stale(self):
        self.assertFalse(cs.is_stale("", self.shas[0], self.repo))
        self.assertFalse(cs.is_stale("f" * 40, self.shas[0], self.repo))

    def test_main_skips_a_stale_head(self):
        old, _, new = self.shas
        with mock.patch.object(cs, "REPO", self.repo), contextlib.redirect_stdout(io.StringIO()) as out, contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(cs.main([new, old]), 0)
        self.assertEqual(out.getvalue().splitlines(), ["skip=true", "services=", "migrate=false"])
        self.assertIn("older", err.getvalue())

    def test_main_deploys_a_newer_head(self):
        old, _, new = self.shas
        with mock.patch.object(cs, "REPO", self.repo), contextlib.redirect_stdout(io.StringIO()) as out:
            self.assertEqual(cs.main([old, new]), 0)
        self.assertEqual(out.getvalue().splitlines(), ["skip=false", "services=", "migrate=false"])

    def test_main_builds_services_that_run_untagged(self):
        old, _, new = self.shas
        images = self.repo / "images.txt"  # inside the temp repo, removed with it
        images.write_text("".join(f"{s}-api ghcr.io/o/bloom-{s}:{old}\n" for s in sorted(ALL - {"order"})) + "order-api bloom-order\n")
        with mock.patch.object(cs, "REPO", self.repo), contextlib.redirect_stdout(io.StringIO()) as out:
            self.assertEqual(cs.main([old, new, str(images)]), 0)
        self.assertEqual(out.getvalue().splitlines(), ["skip=false", "services=order", "migrate=false"])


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
