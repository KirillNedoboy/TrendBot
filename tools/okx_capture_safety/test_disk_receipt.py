import unittest
from unittest.mock import patch
import disk_receipt as d


class DiskReceipt(unittest.TestCase):
    def test_exact_floor_is_not_admission(self):
        result = d.model(5503975424, growth=0, competing=2, approved=True)
        self.assertEqual(result["deficitBytes"], 0)
        self.assertEqual(result["firstModelResult"], "incomplete")
        self.assertEqual(result["status"], "NO-GO")
        self.assertEqual(result["networkAttempts"], 0)
        self.assertFalse(result["coverageVerified"])

    def test_known_and_unknown_bounds(self):
        for growth, extra in [(0, 0), (d.a.BUFFER + 5, 5)]:
            r = d.model(5503975423, growth=growth, competing=2, approved=True)
            self.assertEqual(r["deficitBytes"], 1 + extra)
            self.assertEqual(r["firstModelResult"], "disk")
        self.assertIn("growth-unknown", d.model(0)["blockers"])

    def test_unapproved_and_overbudget(self):
        for claimed, approved in [(2, False), (0, 1), (3, True), (True, True)]:
            r = d.model(10**10, growth=0, competing=claimed, approved=approved)
            self.assertEqual(r["firstModelResult"], "ip-budget")

    def test_missing_disk_does_not_become_zero(self):
        with patch.object(d, "local_free", side_effect=OSError("unavailable")):
            r = d.receipt()
        self.assertIsNone(r["freeBytes"])
        self.assertIsNone(r["deficitBytes"])
        self.assertIn("disk-unavailable", r["blockers"])

    def test_os_receipt_unverified_even_with_headroom(self):
        with patch.object(d, "local_free", return_value=10**10):
            r = d.receipt()
        self.assertEqual(r["freeBytes"], 10**10)
        self.assertIn("ip-budget", r["blockers"])
        self.assertIn("growth-unknown", r["blockers"])
        self.assertEqual(r["plannedLimits"]["reconnect"], 0)


if __name__ == "__main__":
    unittest.main()
