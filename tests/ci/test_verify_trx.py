import tempfile
import unittest
from pathlib import Path

from verify_trx import verify_trx


class VerifyTrxTests(unittest.TestCase):
    def write_trx(self, directory, body):
        path = Path(directory) / "integration.trx"
        path.write_text(body, encoding="utf-8")
        return path

    def test_accepts_nonempty_successful_test_run(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(
                directory,
                '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
                '<ResultSummary><Counters total="3" passed="3" failed="0" notExecuted="0" />'
                '</ResultSummary></TestRun>',
            )
            self.assertEqual(verify_trx(path), (3, 0, 0))

    def test_rejects_missing_result_file(self):
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(ValueError, "missing"):
                verify_trx(Path(directory) / "missing.trx")

    def test_rejects_empty_result_file(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(directory, "")
            with self.assertRaisesRegex(ValueError, "empty"):
                verify_trx(path)

    def test_rejects_malformed_result_file(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(directory, "<TestRun>")
            with self.assertRaisesRegex(ValueError, "malformed"):
                verify_trx(path)

    def test_rejects_zero_test_run(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(
                directory,
                '<TestRun><ResultSummary><Counters total="0" passed="0" failed="0" '
                'notExecuted="0" /></ResultSummary></TestRun>',
            )
            with self.assertRaisesRegex(ValueError, "no tests"):
                verify_trx(path)

    def test_rejects_failed_test_run(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(
                directory,
                '<TestRun><ResultSummary><Counters total="1" passed="0" failed="1" '
                'notExecuted="0" /></ResultSummary></TestRun>',
            )
            with self.assertRaisesRegex(ValueError, "failed"):
                verify_trx(path)

    def test_rejects_unaccounted_test_result(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(
                directory,
                '<TestRun><ResultSummary><Counters total="2" passed="1" failed="0" '
                'notExecuted="0" /></ResultSummary></TestRun>',
            )
            with self.assertRaisesRegex(ValueError, "unaccounted"):
                verify_trx(path)

    def test_rejects_missing_passed_counter(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(
                directory,
                '<TestRun><ResultSummary><Counters total="1" failed="0" '
                'notExecuted="0" /></ResultSummary></TestRun>',
            )
            with self.assertRaisesRegex(ValueError, "missing or invalid"):
                verify_trx(path)

    def test_rejects_skipped_test_run(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(
                directory,
                '<TestRun><ResultSummary><Counters total="1" passed="0" failed="0" '
                'notExecuted="1" /></ResultSummary></TestRun>',
            )
            with self.assertRaisesRegex(ValueError, "skipped"):
                verify_trx(path)

    def test_rejects_missing_counters(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.write_trx(directory, "<TestRun><ResultSummary /></TestRun>")
            with self.assertRaisesRegex(ValueError, "counters"):
                verify_trx(path)


if __name__ == "__main__":
    unittest.main()
