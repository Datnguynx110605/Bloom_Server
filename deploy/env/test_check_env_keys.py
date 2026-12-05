import unittest
from pathlib import Path

from check_env_keys import blank_secret_violations, env_names, main, missing_keys, validated_keys

REPO = Path(__file__).resolve().parents[2]


class CheckEnvKeys(unittest.TestCase):
    def test_validated_keys_from_options(self):
        cs = 'Require("Launch:PassKeys:{i}:Key", k); x = "Launch:PassKeys"; y = "Launch:Mode";'
        self.assertEqual(validated_keys(cs), {"Launch__PassKeys__0__Key"})

    def test_commented_key_counts(self):
        self.assertEqual(env_names("# Order__TaxRateBasisPoints=825\nA=1"), {"Order__TaxRateBasisPoints", "A"})

    def test_prefix_key_covered(self):
        self.assertEqual(missing_keys({"Gateway__RateLimits"}, "# Gateway__RateLimits__auth__Limit=10"), [])
        self.assertEqual(missing_keys({"Gateway__RateLimits"}, "Gateway__RateLimitsX=1"), ["Gateway__RateLimits"])

    def test_secret_must_be_blank(self):
        text = "Payment__Stripe__ApiKey=sk_live_x\nIdentity__ActiveKeyId=k1"
        self.assertEqual(blank_secret_violations(text), ["Payment__Stripe__ApiKey"])

    def test_commented_secret_is_not_a_violation(self):
        self.assertEqual(blank_secret_violations("# Payment__Stripe__ApiKey=sk_live_x"), [])

    def test_repo_passes(self):
        self.assertEqual(main(str(REPO)), 0)


if __name__ == "__main__":
    unittest.main()
