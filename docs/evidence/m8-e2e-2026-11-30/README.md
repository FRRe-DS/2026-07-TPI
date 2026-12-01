# M8 E2E observed evidence, Team 7

Four full sanitized execution logs establish both passing behavior and independent regression detection for issue #14. These are passive copies of existing observations, not new executions or native review approval.

## Identity and results

- Tested implementation: `7cc1fd62d0eab15a4e981df4aa44e248178b76ec`, branch `codex/14-m8-e2e`.
- Tested tree: `141ff481c667ec21f5ce28baffeabbc98a21f971`.
- This separate evidence-only commit is the commit introducing this directory. Its parent is the tested implementation; its own hash is discoverable with `git log --diff-filter=A --format=%H -- docs/evidence/m8-e2e-2026-11-30/README.md`. Execution evidence does not claim to test the later documentation commit.

| Existing observation, 2026-11-30 UTC | QR | Notification | Compose / cleanup | Full output |
|---|---|---|---|---|
| Baseline, 03:03:46–03:06:45 | PASS | PASS | 0 / 0 | [baseline.txt](baseline.txt) |
| QR regression, 03:15:15–03:16:59 | Expected FAIL | PASS | 1 / 0 | [qr-regression.txt](qr-regression.txt) |
| Notification regression, 03:17:58–03:20:27 | PASS | Expected FAIL | 1 / 0 | [notification-regression.txt](notification-regression.txt) |
| Restored original, 03:21:28–03:22:50 | PASS | PASS | 0 / 0 | [restored.txt](restored.txt) |

Failure excerpts: `FAIL: QR single use: /api/v1/qr/validaciones: unexpected HTTP status`, `200 !== 409`; `FAIL: Duplicate assignment notification: Exactly one message appeared in Mailpit: Mailpit message count for the recipient`, `2 !== 1`. The other scenario passes in each mutant. Disposable mutations and cleanup are recorded in full output; they are not implementation changes.

## Provenance and privacy

Raw originals remain unmodified and ignored under `odd/tasks/`. Copies preserve meaningful output, commands, assertions, tested commit identity, timestamps, mutations and cleanup. Transformations remove ANSI/terminal controls, normalize UTF-8/LF and trailing whitespace, redact private absolute host paths, real email addresses, credentials, auth headers and sensitive environment values. Synthetic `.test`/`.invalid` addresses and opaque causal IDs are retained. Redaction markers are not actual credentials. Public image/dependency digests and isolated container IDs are not secrets.

| Copy | Original under `odd/tasks/` | Original raw SHA-256 | Derived file SHA-256 |
|---|---|---|---|
| baseline.txt | e7-baseline-20261130T030346Z.log | `e02646271bb2a2fe327e494aed4dce95eabcd72095652005ab47dbb5238f6b20` | `1e8db1f89bc6bc02a1f9464b07b9c4626b87eb040292ea5b51f9beae20966adf` |
| qr-regression.txt | e7-qr-20261130T031515Z.log | `0233806e2fb426ba71e9230f0f55ce759acdd0821d1ac1a5e639308ec664251f` | `a8ca9a1dc8e76ab190c8b55d1ab64cf2fe4c1f2a186cfcf6d42757cf9b2f0388` |
| notification-regression.txt | e7-email-20261130T031758Z.log | `be9d1339bdcb11eb4d1826c86495dc979c7559c121629af6f1417f330639b9e2` | `aa33ae5356c3430bf527a807296b47973e6fd2ded0febf801581706221afab02` |
| restored.txt | e7-restored-20261130T032128Z.log | `06ae1809510e97f10cae021838cb7b962b2b66596f5fd64c44a7701e8b0e276d` | `9f7201bb50881815fb26dca9ee389c887528f0bc4ab93378cfe0c5be19f41bb6` |

Preparation readback checks all derived bytes against the bounded transformation, original hashes against the independent audit, outcome markers and privacy patterns. No real email, private host path, JWT, private key or terminal-control match remains. Pattern scanning is not native semantic review.

## Independent verification and review disposition

Existing independent functional verification: local `odd/tasks/independent-e7-20261130T042846Z.log` plus its runner/state capture; unchanged implementation rerun passed both scenarios, with empty owned inventories after cleanup. Consolidated local `odd/tasks/independent-eight-log-audit-20261130.log` independently verifies all eight E7/E10 logs, including these four raw hashes. These references are local provenance, not claims that ignored supplements were published.

Native source review: **DECLINED**, not approved. The user selected **Omitir esta vez** for this exact source candidate. Parent validated `action=declined`, `consent=declined_this_candidate`, exact-target match (parent-supplied digest prefix `sha256:c0879dc...`). No native approval receipt exists. RDD remains on and source risk remains high. This passive docs workunit does not reopen the skipped review or manufacture a PASS.

## Local delivery boundary

- Only four generated text copies plus this authored index belong to this commit. No source, tests, workflow, config or ignored tracking is included. Source and CI trees must remain identical to the tested parent.
- Applicable checks: full transformation/hash readback, outcome/privacy checks, staged whitespace and regular `100644` modes. Runtime harness: N/A for passive documentation; no extra Docker run.
- Rollback: remove only this directory, leaving implementation and ignored raw evidence intact.
- Publication: **not performed**. CI run: **pending publication, no URL available**.
- Next: parent-led remote preflight within the separately authorized repository/session scope, then publication and independently observed CI. No fetch, push, GitHub read/write, PR, merge, review START or mode change in this preparation unit.
