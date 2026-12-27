"""Convert a private Wrangler JSON query result to paired numeric training rows."""
import argparse
import csv
import json
import re
from pathlib import Path


def convert(data, output):
    writer = csv.writer(output)
    writer.writerow(["pair_id","part","minute","chip","mode","temp_c","ambient_c",
                     "load_pct","watts","other_watts","rpm","rise_c","previous_watts","previous_other_watts"])
    reports = {}
    for row in data[0]["results"]:
        key, part = row["id"], row["part"]
        if not re.fullmatch("[0-9a-f]{32}",key) or type(part) is not int or part not in (1,2):
            raise ValueError("invalid report identifier")
        samples = json.loads(row["payload"])
        if not 1 <= len(samples) <= 240 or (key,part) in reports:
            raise ValueError("invalid sample count or duplicate")
        points = {}
        for minute,chip,mode,temp,ambient,load,watts,other,rpm in samples:
            if type(minute) is not int or not 0 <= minute <= 43200 or chip not in ("CPU","GPU") or type(mode) is not int or mode not in (0,1):
                raise ValueError("invalid sample metadata")
            for value,lo,hi in [(temp,-50,160),(ambient,-90,80),(load,0,100),(watts,0,2000),
                                (0 if other is None else other,0,2000),(0 if rpm is None else rpm,0,50000)]:
                if type(value) not in (float,int) or not lo <= value <= hi:
                    raise ValueError("invalid sensor value")
            if (minute,chip,mode) in points:
                raise ValueError("duplicate minute")
            points[minute,chip,mode] = (temp,ambient,load,watts,other,rpm)
        reports[key,part] = points
    for (key,part),points in sorted(reports.items()):
        for (minute,chip,mode),values in sorted(points.items()):
            previous = points.get((minute-1,chip,mode))
            lag = previous[3:5] if previous else (None,None)
            writer.writerow([key,part,minute,chip,mode,*values,round(values[0]-values[1],2),*lag])
    return len(reports),sum(part == 2 and (key,1) in reports for key,part in reports)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source",type=Path)
    parser.add_argument("output",type=Path)
    args = parser.parse_args()
    if any(Path(__file__).resolve().parents[2] in p.resolve().parents for p in (args.source,args.output)):
        parser.error("keep study data outside the repository")
    with args.output.open("x",newline="",encoding="utf8") as f:
        print("Reports and complete pairs",convert(json.loads(args.source.read_text(encoding="utf-8-sig")),f))
