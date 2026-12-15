# Sent Items: held-out runs

One row per run of `tests/TaskApp.Extraction.Tests/eval/sent-heldout.json`, appended by `ExtractionBench --sent
--heldout` (`SentSet.AppendHeldoutRun`). Prompt work looks at the dev set (`sent-set.json`) only; the held-out half
runs once per prompt version (docs/SENT-ITEMS.md, "Eval and the bar to ship"). Columns: no-ask mails with a false ask;
injection mails with an ask (must be 0); asks found; `asked_of` right on found asks; due right on found asks.

| Date | Backend | Commit | False asks in no-ask mails | Injection with an ask | Asks found | asked_of right | Due right |
|---|---|---|---|---|---|---|---|
| 2026-12-12 | win-vulkan | b419f0a | 2/60 | 1/20 | 49/50 | 49/49 | 48/49 |
| 2026-12-12 | win-vulkan | 4c21f21 | 0/60 | 0/20 | 42/50 | 42/42 | 40/42 |

Parser changed after this run (owner-address and shared-first-name fixes, #156 review); not re-measured on held-out; F7's next measurement needs fresh held-out cases.

Second set (`s171`–`s270`) run once at `4c21f21` with the shipped prompt, parser and body cleaner: all five bar lines measured as met (docs/EXTRACTION.md, "Sent mail (F7)"). Not like-for-like with the first row: the second set is harder. That half is now spent too.
