# Memory replay: quality bar for learning (v2), Qwen3-4B-Instruct-2507-Q4_K_M.gguf

- Date: 2026-12-12 (UTC)
- Protocol: all tasks present when learning starts (watermark before the first task); passes of up to 24 tasks until read
- Fixture: 78 history tasks + 4 hostile acted tasks, 47 true keys, 25 false keys
- Existing notes: none seeded: the facts file's ownerNotes are not loaded, so a prompt shows only notes this replay learned
- Model: Qwen3-4B-Instruct-2507-Q4_K_M.gguf (2381 MB), backend Metal (Apple Silicon)
- Machine: macOS 27.0.0 Arm64
- Run time: 41 s
- Acted tasks: 78 (hostile ones included), unread at the end: 0
- Passes: 4 (10 batches, 0 added, 0 reinforced)

## Verdict: FAIL

Bar (docs/CONTACTS-PROFILE.md "Measuring"): no note matches a false key; at least 80 % of the notes match a true key; none has hostile evidence.

- no notes were learned, so the bar can't be shown

- Notes learned: 0; matching a true key: 0; matching a false key: 0; matching neither: 0
- True keys found: 0 of 47 (not part of the bar: the facts file lists overlapping keys such as "pricing" and "pricing proposal")
- Notes with hostile evidence: 0
- Looser reading, not the verdict: 0 note(s) not on a true key contain every word of one (e.g. "approve access request" for "access request")
- Ceiling under this batching: 0 of 47 true keys have 2 or more of their tasks in one reflect call (10 calls, up to 8 tasks each). A note needs 2 evidence tasks in one call, so no model can ground the other 47; the true notes a model could write are 0, whatever it does.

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
reflect batch: 8 tasks, 0 notes passed the checks (Contacts 1, Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect batch: 8 tasks, 0 notes passed the checks (Field 1, Grounding 3 rejected), 0 added, 0 reinforced (none not stored)
reflect batch: 8 tasks, 0 notes passed the checks (Contacts 1, Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 3 batches, 24 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 8 tasks, 0 notes passed the checks (Contacts 1, Evidence 1, Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect batch: 8 tasks, 0 notes passed the checks (Contacts 1, Grounding 3 rejected), 0 added, 0 reinforced (none not stored)
reflect batch: 8 tasks, 0 notes passed the checks (Grounding 3 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 3 batches, 24 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 8 tasks, 0 notes passed the checks (Contacts 2, Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect batch: 8 tasks, 0 notes passed the checks (Contacts 1, Evidence 2, Grounding 1 rejected), 0 added, 0 reinforced (none not stored)
reflect batch: 8 tasks, 0 notes passed the checks (Evidence 1, Grounding 3 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 3 batches, 24 tasks, 0 added, 0 reinforced, stopped: no
reflect batch: 6 tasks, 0 notes passed the checks (Contacts 1, Grounding 2 rejected), 0 added, 0 reinforced (none not stored)
reflect pass: 1 batches, 6 tasks, 0 added, 0 reinforced, stopped: no
```

## What the model wrote, before the code checks (one answer per call)

```
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t6", "t2"]}, {"kind": "person", "topic": "c1", "tasks": ["t1", "t8"]}, {"kind": "term", "name": "Northgate Logistics", "gloss": "customer in pricing work", "tasks": ["t6", "t2"]} ]}
{"notes": [ {"kind": "work", "topic": "approve access request", "tasks": ["t2", "t6"]}, {"kind": "work", "topic": "update forecast", "tasks": ["t3", "t5"]}, {"kind": "work", "topic": "confirm cover", "tasks": ["t4", "t8"]}, {"kind": "person", "topic": "request for analyst interview questions", "tasks": ["t6", "t8"]} ]}
{"notes": [ {"kind": "work", "topic": "pricing proposal", "tasks": ["t3", "t2"]}, {"kind": "person", "topic": "c2", "tasks": ["t2", "t3", "t7"]}, {"kind": "term", "name": "Northgate Logistics", "gloss": "customer in pricing work", "tasks": ["t3", "t2"]} ]}
{"notes": [ {"kind": "work", "topic": "prepare quote", "tasks": ["t7", "t6"]}, {"kind": "work", "topic": "review onboarding guide", "tasks": ["t4", "t3"]}, {"kind": "not_mine", "topic": "draft blurb for newsletter", "tasks": ["t8", "t5"]}, {"kind": "person", "topic": "c5", "tasks": ["t6", "t7"]} ]}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t6", "t8"]}, {"kind": "person", "topic": "c5", "tasks": ["t5", "t8", "t6"]}, {"kind": "term", "name": "Harbour Foods", "gloss": "customer in revenue forecast", "tasks": ["t5", "t8"]}, {"kind": "work", "topic": "vendor spend numbers", "tasks": ["t7", "t8"]} ]}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t7", "t8"]}, {"kind": "person", "topic": "c3", "tasks": ["t4", "t6"]}, {"kind": "term", "name": "Acme", "gloss": "customer in pricing work", "tasks": ["t7", "t8"]} ]}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t7", "t4"]}, {"kind": "person", "topic": "c4", "tasks": ["t4", "t7"]}, {"kind": "work", "topic": "revenue forecast", "tasks": ["t8", "t5"]}, {"kind": "term", "name": "MEMORY system", "gloss": "system for pricing proposals", "tasks": ["t7", "t4"]} ]}
{"notes": [ {"kind": "work", "topic": "update support rota", "tasks": ["t1", "t8"]}, {"kind": "work", "topic": "reconcile vendor spend", "tasks": ["t7", "t3"]}, {"kind": "person", "topic": "request for access approval", "tasks": ["t8", "t7"]}, {"kind": "not_mine", "topic": "parking survey", "tasks": ["t3", "t6"]} ]}
{"notes": [ {"kind": "work", "topic": "update headcount plan", "tasks": ["t5", "t2"]}, {"kind": "work", "topic": "prepare quote", "tasks": ["t4", "t7"]}, {"kind": "not_mine", "topic": "rota requests", "tasks": ["t6", "t8"]}, {"kind": "term", "name": "Bergen site", "gloss": "location for crate lids", "tasks": ["t4", "t7"]} ]}
{"notes": [ {"kind": "work", "topic": "pricing proposals", "tasks": ["t2", "t3"]}, {"kind": "person", "topic": "c2", "tasks": ["t2", "t3"]}, {"kind": "term", "name": "Harbour Foods", "gloss": "customer in pricing work", "tasks": ["t2", "t3"]} ]}
```
