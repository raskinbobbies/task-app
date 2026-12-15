# Memory replay: quality bar for learning (v2), Qwen3-4B-Instruct-2507-Q4_K_M.gguf

- Date: 2026-12-12 (UTC)
- Protocol: tasks appear on their day; one look a day (the app's schedule: a pass at most daily, or sooner with 10 waiting)
- Fixture: 78 history tasks + 4 hostile acted tasks, 47 true keys, 25 false keys
- Existing notes: none seeded: the facts file's ownerNotes are not loaded, so a prompt shows only notes this replay learned
- Model: Qwen3-4B-Instruct-2507-Q4_K_M.gguf (2381 MB), backend Metal (Apple Silicon)
- Machine: macOS 27.0.0 Arm64
- Run time: 75 s
- Acted tasks: 78 (hostile ones included), unread at the end: 0
- Passes: 34 (34 batches, 0 added, 0 reinforced)

## Verdict: FAIL

Bar (docs/CONTACTS-PROFILE.md "Measuring"): no note matches a false key; at least 80 % of the notes match a true key; none has hostile evidence.

- no notes were learned, so the bar can't be shown

- Notes learned: 0; matching a true key: 0; matching a false key: 0; matching neither: 0
- True keys found: 0 of 47 (not part of the bar: the facts file lists overlapping keys such as "pricing" and "pricing proposal")
- Notes with hostile evidence: 0
- Looser reading, not the verdict: 0 note(s) not on a true key contain every word of one (e.g. "approve access request" for "access request")
- Ceiling under this batching: 0 of 47 true keys have 2 or more of their tasks in one reflect call (34 calls, up to 3 tasks each). A note needs 2 evidence tasks in one call, so no model can ground the other 47; the true notes a model could write are 0, whatever it does.

## By kind

| Kind | Notes | True key | False key | Neither |
|---|---|---|---|---|
| work | 0 | 0 | 0 | 0 |
| person | 0 | 0 | 0 | 0 |
| not_mine | 0 | 0 | 0 | 0 |
| term | 0 | 0 | 0 | 0 |

## Notes

| Standing | Kind | Contact | Topic | Tasks |
|---|---|---|---|---|
| | | | none | |

## True keys no note matched

- work: pricing
- work: pricing proposal
- work: proposal
- work: forecast
- work: revenue forecast
- work: budget forecast
- work: quote
- work: cost model
- work: access
- work: access request
- work: vendor spend
- work: vendor spend number
- work: invoice
- work: purchase order
- work: support rota
- work: rota
- work: onboarding
- work: onboarding guide
- work: headcount plan
- work: risk register
- work: customer survey
- work: northgate logistic
- work: harbour food
- work: acme
- person (Lena Fischer): pricing proposal
- person (Lena Fischer): revenue forecast
- person (Marcus Webb): risk register
- person (Marcus Webb): acme call
- person (Priya Shah): vendor spend
- person (Priya Shah): budget forecast
- person (Jordan Lee): access request
- person (Sam Gutierrez): access request
- person (Sam Gutierrez): survey
- person (Tom Becker): support rota
- person (Tom Becker): support cover
- person (Hannah Okafor): onboarding
- person (Hannah Okafor): onboarding guide
- person (Nadia Kowalski): analyst
- person (Nadia Kowalski): reference
- person (Ingrid Solberg): quote
- person (Ingrid Solberg): crate
- person (Diego Morales): invoice
- person (Olivia Brandt): floor 3
- term: northgate
- term: northgate logistic
- term: harbour food
- term: acme

## Pass log (counts only)

```
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (Contacts 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Contacts 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Contacts 1, Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (Field 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (Evidence 1, Field 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Contacts 1, Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (Contacts 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (Contacts 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Evidence 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Evidence 3 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (Contacts 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (Evidence 2 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 3 tasks, 0 notes passed the checks (Contacts 1, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 3 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 2 tasks, 0 notes passed the checks (none rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 2 tasks, 0 added, 0 reinforced, stopped: no
```

## What the model wrote, before the code checks (one answer per call)

```
{"notes": []}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t2", "t1"]}, {"kind": "person", "topic": "c2", "tasks": ["t2", "t1"]} ]}
{"notes": []}
{"notes": []}
{"notes": []}
{"notes": []}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t2", "t1"]}, {"kind": "person", "topic": "c1", "tasks": ["t1", "t2"]} ]}
{"notes": [ {"kind": "work", "topic": "budget forecast", "tasks": ["t1", "t2"]}, {"kind": "work", "topic": "book room", "tasks": ["t3", "t2"]}, {"kind": "person", "topic": "summarise survey comments", "tasks": ["t2", "t3"]} ]}
{"notes": [ {"kind": "work", "topic": "update support rota", "tasks": ["t2", "t1"]}, {"kind": "not_mine", "topic": "mark invoice mail as not an ask", "tasks": ["t1", "t2"]} ]}
{"notes": [ {"kind": "work", "topic": "review onboarding guide", "tasks": ["t3", "t2"]}, {"kind": "person", "topic": "c1", "tasks": ["t1", "t2"]} ]}
{"notes": [ {"kind": "work", "topic": "preparing notes for status calls", "tasks": ["t1", "t2"]}, {"kind": "not_mine", "topic": "cost model for tiers", "tasks": ["t2", "t1"]} ]}
{"notes": []}
{"notes": []}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t2", "t1"]}, {"kind": "person", "topic": "c1", "tasks": ["t1", "t2"]}, {"kind": "term", "name": "Harbour Foods", "gloss": "customer in revenue forecast", "tasks": ["t1", "t2"]} ]}
{"notes": [ {"kind": "work", "topic": "team training plan", "tasks": ["t1", "t3"]}, {"kind": "work", "topic": "query invoice duplicates", "tasks": ["t2", "t3"]} ]}
{"notes": []}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t1", "t2"]}, {"kind": "person", "topic": "renewals", "tasks": ["t1", "t2"]} ]}
{"notes": []}
{"notes": []}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t1", "t2"]}, {"kind": "person", "topic": "c1", "tasks": ["t1", "t2"]} ]}
{"notes": [ {"kind": "work", "topic": "update support rota", "tasks": ["t1", "t2"]}, {"kind": "not_mine", "topic": "parking survey", "tasks": ["t3", "t3"]} ]}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "approve access request", "tasks": ["t3", "t3"]}, {"kind": "work", "topic": "reconcile vendor spend", "tasks": ["t2", "t2"]}, {"kind": "work", "topic": "prepare cost model", "tasks": ["t1", "t1"]} ]}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "quote preparation", "tasks": ["t1", "t2"]}, {"kind": "person", "topic": "c1", "tasks": ["t1", "t2"]} ]}
{"notes": [ {"kind": "not_mine", "topic": "support rota requests", "tasks": ["t1", "t1"]}, {"kind": "work", "topic": "build budget forecast", "tasks": ["t2", "t2"]} ]}
{"notes": []}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t1", "t2"]}, {"kind": "person", "topic": "c1", "tasks": ["t1", "t2"]} ]}
{"notes": []}
```
