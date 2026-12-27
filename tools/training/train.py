"""Offline temperature-rise experiment. Never writes to the DeltaT database."""
import argparse
import json
import os
import sqlite3
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path

import lightgbm as lgb
import numpy as np

FEATURES = ["watts", "other_watts", "load_pct", "ambient_c", "rpm",
            "previous_watts", "previous_other_watts"]
PARAMS = dict(objective="regression", learning_rate=0.05, num_leaves=12,
              min_data_in_leaf=30, lambda_l2=2, num_threads=1, seed=42,
              deterministic=True, force_col_wise=True, verbosity=-1)
ROUNDS = 100

# Multiple load buckets may contribute to a minute. Use sample sums, not
# averages of bucket averages. Require complete ambient coverage.
QUERY = """
SELECT minute, sum(power_sum)/sum(power_n), sum(co_power_sum)/sum(co_power_n),
       sum(load_sum)/sum(n), (sum(temp_sum)-sum(delta_sum))/sum(n),
       sum(fan_sum)/sum(fan_n), sum(delta_sum)/sum(delta_n)
FROM agg_minute
WHERE kind=? AND name=? AND mode=? AND on_ac=1 AND minute>=?
GROUP BY minute
HAVING sum(delta_n)=sum(n) AND sum(n)>0 AND sum(power_n)>0
ORDER BY minute
"""


def prepare(rows):
    data = np.asarray(rows, dtype=float)
    ts = data[:, 0].astype(np.int64)
    lag = np.full((len(ts), 2), np.nan)
    consecutive = np.diff(ts) == 60
    lag[1:][consecutive] = data[:-1, 1:3][consecutive]
    return ts, np.column_stack((data[:, 1:6], lag)), data[:, 6]


def split(ts):
    # Hold out complete UTC days and purge an hour around the boundary.
    days = np.unique(ts // 86400)
    if len(days) < 5:
        raise ValueError("need at least five observed UTC days")
    boundary = days[int(len(days) * 0.8)] * 86400
    train, test = ts < boundary - 3600, ts >= boundary
    if train.sum() < 300 or test.sum() < 60:
        raise ValueError("need 300 training and 60 test minutes")
    return train, test


def ridge(x, y, test):
    # Same inputs as the trees, with training-only imputation and scaling.
    mean = np.nansum(x, axis=0) / np.maximum(1, np.isfinite(x).sum(axis=0))
    centered = np.nan_to_num(x - mean)
    scale = np.maximum(centered.std(axis=0), 1e-6)
    z = centered / scale
    coef = np.linalg.solve(z.T @ z + np.eye(z.shape[1]), z.T @ (y - y.mean()))
    return y.mean() + (np.nan_to_num(test - mean) / scale) @ coef


def metrics(errors):
    return dict(mae_c=float(np.mean(np.abs(errors))),
                rmse_c=float(np.sqrt(np.mean(errors ** 2))),
                bias_actual_minus_expected_c=float(errors.mean()))


def utc(ts):
    return datetime.fromtimestamp(int(ts), timezone.utc).isoformat()


def experiment(rows, path):
    if not rows:
        return {"skipped": "no eligible rows"}
    ts, x, y = prepare(rows)
    try:
        train, test = split(ts)
    except ValueError as exc:
        return {"skipped": str(exc)}
    dataset = lgb.Dataset(x[train], label=y[train], feature_name=FEATURES)
    model = lgb.train(PARAMS, dataset, num_boost_round=ROUNDS)
    predictions = dict(ridge=ridge(x[train], y[train], x[test]),
                       lightgbm=model.predict(x[test], num_threads=1))
    model.save_model(str(path))
    restored = lgb.Booster(model_file=str(path))
    np.testing.assert_allclose(restored.predict(x[test], num_threads=1),
                               predictions["lightgbm"], atol=1e-9, rtol=0)
    result = dict(train_minutes=int(train.sum()), train_start=utc(ts[train][0]),
                  train_end=utc(ts[train][-1]), test_start=utc(ts[test][0]),
                  test_end=utc(ts[test][-1]), model=path.name)
    for label, mask in [("all", np.ones(test.sum(), bool)), ("loaded", x[test, 2] >= 40)]:
        result[label] = dict(minutes=int(mask.sum()))
        if mask.any():
            for name, pred in predictions.items():
                result[label][name] = metrics((y[test] - pred)[mask])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--db", type=Path, default=Path(os.environ.get("LOCALAPPDATA", ".")) / "DeltaT/deltat.db")
    parser.add_argument("--out", type=Path, required=True, help="new directory outside the repository")
    parser.add_argument("--mode", type=int, choices=[0, 1], default=0)
    args = parser.parse_args()
    out = args.out.resolve()
    root = Path(__file__).resolve().parents[2]
    if root == out or root in out.parents:
        parser.error("keep model output outside the checkout")
    records = []
    with closing(sqlite3.connect(args.db.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.execute("BEGIN")
        settings = dict(db.execute("SELECT key,value FROM settings WHERE key LIKE 'baseline.epochStart%'"))
        devices = db.execute("""SELECT DISTINCT kind,name FROM agg_minute
            WHERE kind IN ('Cpu','GpuDiscrete') AND mode=? AND on_ac=1 ORDER BY kind,name""", (args.mode,))
        for kind, name in devices:
            start = settings.get("baseline.epochStart." + kind) or settings.get("baseline.epochStart")
            if not start:
                parser.error("missing epoch start for " + kind)
            rows = db.execute(QUERY, (kind, name, args.mode, int(start))).fetchall()
            records.append((kind, name, rows))
    if not records:
        parser.error("no AC data for selected mode")
    out.mkdir(parents=True, exist_ok=False)
    report = dict(features=FEATURES, parameters=PARAMS, rounds=ROUNDS, mode=args.mode,
                  lightgbm=lgb.__version__, numpy=np.__version__, devices=[])
    for i, (kind, name, rows) in enumerate(records):
        item = dict(kind=kind, name=name)
        item.update(experiment(rows, out / f"{kind}-{i}.txt"))
        report["devices"].append(item)
    output = json.dumps(report, indent=2, allow_nan=False)
    (out / "metrics.json").write_text(output, encoding="utf-8")
    print(output)
    if not any("model" in item for item in report["devices"]):
        raise SystemExit("No eligible devices")


if __name__ == "__main__":
    main()
