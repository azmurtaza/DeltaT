"""Evaluate LightGBM on private, converted thermal study reports."""
import argparse
import csv
import json
from collections import defaultdict
from pathlib import Path

import lightgbm as lgb
import numpy as np

from train import FEATURES, PARAMS, ROUNDS, metrics


def load_samples(source):
    groups = defaultdict(list)
    parts = defaultdict(set)
    with source.open(newline="", encoding="utf-8") as handle:
        for row in csv.DictReader(handle):
            pair = row["pair_id"]
            chip, mode = row["chip"], row["mode"]
            if chip not in ("CPU", "GPU") or mode not in ("0", "1"):
                raise ValueError("invalid chip or ambient mode")
            parts[pair].add(row["part"])
            features = [float(row[name]) if row[name] else np.nan for name in FEATURES]
            groups[chip, mode].append((pair, features, float(row["rise_c"])))
    complete = sorted(pair for pair, windows in parts.items() if windows == {"1", "2"})
    return groups, complete


def evaluate(samples, test_ids, complete_ids, model_path):
    train_ids = complete_ids - test_ids
    train_rows = [row for row in samples if row[0] in train_ids]
    test_rows = [row for row in samples if row[0] in test_ids]
    result = dict(train_minutes=len(train_rows), test_minutes=len(test_rows),
                  train_pairs=len({row[0] for row in train_rows}),
                  test_pairs=len({row[0] for row in test_rows}))
    if (result["train_pairs"] < 4 or result["test_pairs"] < 2
            or len(train_rows) < 300 or len(test_rows) < 60):
        return {**result, "skipped": "need 4 training pairs, 2 test pairs, 300 training and 60 test minutes"}

    _, train_x, train_y = zip(*train_rows)
    _, test_x, test_y = zip(*test_rows)
    test_x = np.asarray(test_x)
    dataset = lgb.Dataset(np.asarray(train_x), label=np.asarray(train_y), feature_name=FEATURES)
    model = lgb.train(PARAMS, dataset, num_boost_round=ROUNDS)
    expected = model.predict(test_x, num_threads=1)
    model.save_model(str(model_path))
    restored = lgb.Booster(model_file=str(model_path))
    np.testing.assert_allclose(restored.predict(test_x, num_threads=1), expected, rtol=0, atol=1e-9)
    errors = np.asarray(test_y) - expected
    loaded = test_x[:, FEATURES.index("load_pct")] >= 40
    return {**result, "model": model_path.name, "all": metrics(errors),
            "loaded_minutes": int(loaded.sum()), "loaded": metrics(errors[loaded]) if loaded.any() else None}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("samples", type=Path, help="private samples.csv from the study processor")
    parser.add_argument("--out", type=Path, required=True, help="new private directory outside the repository")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[2]
    if any(path == root or root in path.parents for path in (args.samples.resolve(), args.out.resolve())):
        parser.error("keep study data and artifacts outside the repository")

    groups, complete = load_samples(args.samples)
    # One deterministic split across every chip and ambient mode. Both
    # windows of a participant always go into the same partition.
    rng = np.random.default_rng(42)
    rng.shuffle(complete)
    test_ids = set(complete[:max(2, (len(complete) + 4) // 5)]) if len(complete) >= 6 else set()
    complete_ids = set(complete)
    args.out.mkdir(parents=True, exist_ok=False)
    report = dict(features=FEATURES, parameters=PARAMS, rounds=ROUNDS,
                  lightgbm=lgb.__version__, complete_pairs=len(complete), models=[])
    for (chip, mode), samples in sorted(groups.items()):
        result = evaluate(samples, test_ids, complete_ids, args.out / f"{chip}-mode-{mode}.txt")
        report["models"].append(dict(chip=chip, mode=mode, **result))
    output = json.dumps(report, indent=2, allow_nan=False)
    (args.out / "metrics.json").write_text(output, encoding="utf-8")
    print(output)
    if not any("model" in item for item in report["models"]):
        raise SystemExit("No eligible study groups")


if __name__ == "__main__":
    main()
