import csv
import sys

count = 0
preview = []
with open(sys.argv[1], encoding="utf-8-sig", newline="") as results:
    for row in csv.DictReader(results):
        count += 1
        if len(preview) < 5:
            location = row["Module Offset"] or row["File Offset"]
            preview.append(f"{location} = {row['Current']}")

print(f"Matches: {count}")
for entry in preview:
    print(entry)
