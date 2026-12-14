# unity-async-addressables-engineer

A Claude Code / Claude.ai **skill** that reviews and designs production Unity asset systems built on
**UniTask + Addressables** — handle ownership and release, cancellation semantics, memory and leak
diagnosis, AssetBundle group layout, remote content delivery, content-update/patch pipelines, and the
profiling evidence that decides between hypotheses.

It is written to behave like a senior engineer doing a review, not like an API cheatsheet. The design
brief is [`unity-async-addressables-skill-description.md`](unity-async-addressables-skill-description.md).

## Install

Copy the skill folder into your skills directory, then restart Claude Code:

```bash
# user-level (all projects)
cp -r unity-async-addressables-engineer ~/.claude/skills/

# or project-level
cp -r unity-async-addressables-engineer <your-unity-project>/.claude/skills/
```

It triggers on Unity asset-loading topics — Addressables, AssetBundles, UniTask, async/await in Unity,
asset memory, download size, patch size — including phrasings that never name the packages, such as
"review my loader", "memory keeps growing after a few battles", or "why is our patch 800 MB".

## Layout

```
unity-async-addressables-engineer/
├── SKILL.md                 always-loaded router: version probe → routing → invariants → output shape
├── references/              read on demand, one domain each
│   ├── sources.md               source-priority ladder, doc-URL patterns, version-probe procedure
│   ├── unitask.md               primitive mechanics: PlayerLoop timing, exceptions, cancellation
│   ├── async-patterns.md        composition: pipelines, bounded concurrency, lifecycle binding
│   ├── addressables-runtime.md  handles, refcounts, load vs instantiate, scenes, download APIs
│   ├── asset-ownership.md       ownership models: service, lease, scope, refcount cache, pooling
│   ├── bundle-packing.md        packing modes, duplication, size vs count, Build Layout evidence
│   ├── remote-content.md        profiles, catalogs, CDN, client cache, environments, rollback
│   ├── content-update.md        content state file, update restrictions, patch-size engineering, CI
│   ├── profiling.md             tools, markers, memory model, symptom playbook
│   ├── review-checklist.md      intake + per-domain checklists, severity, output template
│   └── pitfalls.md              symptom-driven anti-pattern catalog (entries AS/CN/OW/IN/CC/PK/RM/VF + number)
├── templates/               C# reference implementations to adapt (see templates/README.md)
└── evals/                   test prompts + fixtures for checking the skill (never loaded at runtime)
tools/
└── compile_templates.py     type-checks templates/ outside the Editor against a given Addressables + UniTask
```

## How it is grounded

Content was researched against primary sources — Unity Addressables package documentation (version-pinned),
Unity Manual and ScriptReference, `Unity-Technologies/Addressables-Sample`, and `Cysharp/UniTask` source,
releases and issues — and then adversarially fact-checked against those sources again.

Three properties are deliberate:

- **Version-scoped.** Addressables has five major lines in the wild (1.x through 5.x) that differ on
  cancellation, awaiting and catalogs. Facts were last checked against package source in 2026-12
  (Addressables up to 5.0.0, UniTask up to 2.5.11). Claims carry a version scope; the skill probes the project's actual
  versions before making version-sensitive statements, and never says "latest".
- **Honest about uncertainty.** Anything that could not be verified from an official source is marked
  `> Unverified:` together with the exact way to check it. Package *mirrors* are labelled as mirrors and are
  never treated as proof that an API is supported.
- **Evidence-led.** Packing and performance conclusions ask for the Build Layout Report or a profiler capture
  rather than asserting a verdict, and hypotheses are labelled as hypotheses.

`templates/` is **type-checked but never run**: the files compile without errors against UniTask 2.5.11
and Addressables 1.21.21 / 2.11.2 / 5.0.0 (see [`tools/compile_templates.py`](tools/compile_templates.py)),
and none of them has executed in a Unity player. Treat them as starting points to adapt and validate
against your own Unity, Addressables and UniTask versions.
