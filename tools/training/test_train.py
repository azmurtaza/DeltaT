import sqlite3
import tempfile
import unittest
from pathlib import Path

import numpy as np

import train


class TrainingTests(unittest.TestCase):
    def test_aggregation_and_filters(self):
        db = sqlite3.connect(":memory:")
        self.addCleanup(db.close)
        db.execute("""CREATE TABLE agg_minute(minute,kind,name,mode,on_ac,n,
            power_sum REAL,power_n,co_power_sum REAL,co_power_n,load_sum REAL,
            temp_sum REAL,delta_sum REAL,delta_n,fan_sum REAL,fan_n)""")
        for minute, mode, ac, n, count in [(60,0,1,1,1), (60,0,1,2,2),
                                          (120,0,1,2,1), (60,1,1,1,1),
                                          (60,0,0,1,1), (0,0,1,1,1)]:
            db.execute("INSERT INTO agg_minute VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                       (minute,"Cpu","test",mode,ac,n,15,n,0,0,30,60*n,40*n,count,0,0))
        rows = db.execute(train.QUERY, ("Cpu","test",0,60)).fetchall()
        self.assertEqual(rows, [(60,10,None,20,20,None,40)])

    def test_previous_power_resets_on_gap(self):
        rows = [(t, t, None, 50, 25, None, 40) for t in (60,120,240)]
        _, x, _ = train.prepare(rows)
        np.testing.assert_equal(x[:, 5], [np.nan, 60, np.nan])

    def test_sparse_input_abstains(self):
        self.assertIn("skipped", train.experiment([], None))
        with self.assertRaises(ValueError):
            train.split(np.arange(1000) * 60)

    def test_day_split_with_gap(self):
        ts = np.arange(5 * 1440) * 60
        early, late = train.split(ts)
        self.assertEqual(ts[late].min(), 4 * 86400)
        self.assertGreater(ts[late].min() - ts[early].max(), 3600)

    def test_saved_predictions_and_holdout_isolation(self):
        rows = [(day*86400 + i*60, i, None, i, 25, None, 10+i/2)
                for day in range(5) for i in range(100)]
        with tempfile.TemporaryDirectory() as folder:
            a, b = Path(folder)/"a.txt", Path(folder)/"b.txt"
            result = train.experiment(rows, a)
            self.assertEqual(result["loaded"]["minutes"], 60)
            changed = [r[:-1] + (r[-1]+10,) for r in rows[-100:]]
            other = train.experiment(rows[:-100]+changed, b)
            self.assertEqual(a.read_bytes(), b.read_bytes())
            self.assertGreater(other["all"]["lightgbm"]["mae_c"],
                               result["all"]["lightgbm"]["mae_c"])


if __name__ == "__main__":
    unittest.main()
