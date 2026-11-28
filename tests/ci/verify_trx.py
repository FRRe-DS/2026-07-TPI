#!/usr/bin/env python3
"""Fail closed unless a TRX file contains only successful executed tests."""

import argparse
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def verify_trx(path):
    path = Path(path)
    if not path.is_file():
        raise ValueError(f"missing TRX result file: {path}")
    if path.stat().st_size == 0:
        raise ValueError(f"empty TRX result file: {path}")

    try:
        root = ET.parse(path).getroot()
    except (ET.ParseError, OSError) as error:
        raise ValueError(f"malformed TRX result file: {error}") from error

    summary = next((node for node in root if node.tag.endswith("ResultSummary")), None)
    counters = (
        next((node for node in summary if node.tag.endswith("Counters")), None)
        if summary is not None
        else None
    )
    if counters is None:
        raise ValueError("TRX result is missing summary counters")

    try:
        total = int(counters.attrib["total"])
        passed = int(counters.attrib["passed"])
        failed = int(counters.attrib["failed"])
        skipped = int(counters.attrib["notExecuted"]) + int(counters.attrib.get("notRunnable", "0"))
    except (KeyError, ValueError) as error:
        raise ValueError("TRX summary counters are missing or invalid") from error

    if total < 0 or failed < 0 or skipped < 0:
        raise ValueError("TRX summary counters cannot be negative")
    if total == 0:
        raise ValueError("integration test run contains no tests")
    if failed:
        raise ValueError(f"integration test run contains {failed} failed test(s)")
    if skipped:
        raise ValueError(f"integration test run contains {skipped} skipped test(s)")
    if passed != total:
        raise ValueError(f"integration test run contains {total - passed} unaccounted test result(s)")
    return total, failed, skipped


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trx", type=Path, help="path to the integration test TRX result")
    args = parser.parse_args()
    try:
        total, failed, skipped = verify_trx(args.trx)
    except ValueError as error:
        print(f"TRX verification failed: {error}", file=sys.stderr)
        return 1
    print(f"TRX verification passed: {total} test(s), {failed} failed, {skipped} skipped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
