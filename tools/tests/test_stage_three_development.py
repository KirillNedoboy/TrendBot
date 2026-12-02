import datetime as dt
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("stage_three_probe", Path(__file__).resolve().parents[1] / "analyze-stage-three-development.py")
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)


class StageThreeDevelopmentTests(unittest.TestCase):
    def test_half_open_time_blocks_and_interpolated_quantiles(self):
        monday = dt.datetime(2023, 8, 7, tzinfo=dt.timezone.utc)
        self.assertEqual(monday, probe.block_start(monday + dt.timedelta(days=6, hours=23), 1))
        self.assertEqual(monday + dt.timedelta(days=7), probe.block_start(monday + dt.timedelta(days=7), 1))
        self.assertEqual(3, probe.quantile([0, 2, 4, 6], .5))

    def test_transitive_overlap_collapses_but_touching_half_open_intervals_do_not(self):
        values = probe.interval_components([(0, 3), (2, 5), (4, 8), (8, 9)])
        self.assertEqual([[0, 8, 3], [8, 9, 1]], values)

    def test_precision_resamples_whole_time_blocks_and_remains_inconclusive(self):
        rows = []
        start = dt.datetime(2023, 1, 2, 10, tzinfo=dt.timezone.utc)
        for i, result in enumerate([-1, .5, 1.5, 3]):
            cut = start + dt.timedelta(weeks=4 * i)
            rows.append(dict(trial=probe.PRIMARY[0][0], timeframe="30m", opportunityId=str(i),
                             detectedAt=cut.isoformat(), confirmedAt=cut.isoformat(),
                             outcomes=[dict(exit="ohlc-reference-FixedTarget-v1", state="closed",
                                            exitedAt=(cut + dt.timedelta(hours=3)).isoformat(), modeledNet=[result, result, result])]))
        first = probe.pilot(rows)
        self.assertEqual(first, probe.pilot(rows))
        self.assertGreater(first[0]["halfWidthPercentagePoints"], .1)
        self.assertEqual("INCONCLUSIVE", first[0]["verdict"])
        self.assertFalse(first[0]["independenceGuaranteed"])

    def test_independent_kernel_and_steady_state_gain(self):
        result = probe.math_probe()
        self.assertAlmostEqual(.480683, result["mlmaKernelNewest"], delta=1e-6)
        self.assertAlmostEqual(-.022702, result["mlmaKernelOldest"], delta=1e-6)
        self.assertAlmostEqual(.11368974403808214, result["kalmanGain"], places=12)
        self.assertAlmostEqual(14.295868162611347, result["cascadeLowFrequencyLagBars"], places=10)


if __name__ == "__main__":
    unittest.main()
