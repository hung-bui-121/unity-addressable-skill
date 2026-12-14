# Evals

Test prompts for `unity-async-addressables-engineer`. Nothing here is loaded when the skill runs.

| File | What it is |
|---|---|
| `evals.json` | 11 task prompts with expectations, in the `skill-creator` schema (`skill_name`, `evals[].prompt`, `expected_output`, `files`, `expectations`). `class` is this skill's triage class: **A** direct question (4), **B** design (3), **C** code under review (4). |
| `files/*.cs` | Fixtures for the class C prompts. Each has seeded defects; they are deliberately wrong and must not be copied into a project. |
| `trigger-evals.json` | 22 queries for checking the `description` field: 12 that should load the skill, 10 near-misses that should not. |

## What the classes are checking

- **A** — the answer is short and direct (no review template for a one-line question), correct, and scoped
  to a version.
- **B** — the design names an owner for every handle, a cancellation shape, version scope and a
  measurement plan, and invents no performance numbers.
- **C** — findings are severity-ordered and proportional, each seeded defect is found, and the corrected
  code follows the skill's own rules (handle owned before the first `await`, one release owner, no
  token on the handle await for UniTask ≤ 2.5.11).

## Running

With the `skill-creator` skill: point it at this skill folder and ask it to run the evals; it runs each
prompt with and without the skill and grades the expectations. By hand: start a fresh session with the
skill installed, paste the prompt (attach the listed file for class C), and grade each expectation
pass/fail.

The expectations are written against behaviour, not against pitfall IDs or section numbers, so they
survive edits to the references. When a reference fact changes (a new UniTask release that fixes
issue #649, a new Addressables major), re-read evals 3, 5, 8 and 11 first — they encode
version-dependent answers.
