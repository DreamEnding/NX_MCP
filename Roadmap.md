# [Roadmap] NX_MCP 2026 Q4, with H1 2027 outlook

> **Local progress update:** 2026-12-27 · **Next refresh:** early January 2027
> **Scope:** Q4 2026 is planned in detail; H1 2027 is direction, not commitment.
> This issue is pinned. Each quarter gets a new issue; the previous one is closed with a link.

**North star.** An agent should be able to change a real Siemens NX model *and prove
the change is correct*, without arbitrary code execution. Every capability we add
serves that loop:

**inspect → mutate → measure → compare with intent → repair or stop**

We grow the certified surface only as fast as we can verify it on real NX.

## TL;DR

- **Q4 theme: ship `0.2.0`, then close the verification loop in `0.3.0`.**
- `0.2.0` is blocked on **evidence, not features**. M1 tooling is implemented;
  NX2506 Python development-tree acceptance passed, but matching clean-candidate
  Python/NX2506 and GUI/NX2206 evidence is pending (see [M1 status](docs/m1-status.md)).
- Both bridges verified `20 × 10 × 12.5 mm → 2500 mm³` through MCP on NX 2506
  and rejected a 13 mm extrusion. Inspection remains opt-in pending review.
- [Opt-in mechanical tools](docs/mechanical.md) passed eleven real NX 2506
  scenarios per bridge. Public promotion, associative patterns and broader
  feature coverage remain open.

---

## Since the last update (Aug – Sep 2026)

| What landed | Where |
| --- | --- |
| Official MCP Python SDK v2 sidecar (`mcp>=2.2,<3`) | c91e5cf |
| Interactive C# GUI bridge, validated on NX2206 | #7, @mikbalarikan |
| STEP export: staged output, stale-file bug fixed in both bridges | #6, #7 |
| C# bridge: cross-process startup lock, per-writer temporary descriptor | a453c55 |
| CI split into PR checks / weekly compatibility / manual real-NX; real-NX builds the full add-in | a018668 |
| `nx-modeling` skill and independent STEP→USD validation | c5d12ef |
| M1 status identity, runtime evidence, acceptance/restart tooling and release docs | 8f5b123 |

---

## Where we are: evidence

A result counts as evidence only when it names the NX build, the bridge, and the
commit it ran on.

| Bridge | NX2206 (2206.9101) | NX2506 (2506.4021) | NX2606 |
| --- | --- | --- | --- |
| Python batch | 20 runs + negative cases, 2026-09-20, pre-a453c55 (#6) | 20 numeric runs in 25 tests, 2026-12-27, dirty tree at `618da9b` | not run |
| C# GUI | 20 runs + negative cases, 2026-09-20, pre-a453c55 (#7) | 20 numeric runs in 25 tests, 2026-12-27, dirty tree at `618da9b` | not run (#5 explores 2606 hosting) |
| Restart test | blocked by `-nx` (#8) | Both development bridges passed the original restart tests on 2026-12-27. See [M1 evidence](docs/m1-status.md). | not run |

Development-tree Python/NX2506 acceptance was rerun on 2026-10-01 at base
`5a404c9`, with uncommitted M1 changes: 20 iterations, line-profile/solid STEP,
negative cases and independent-process restart passed. Those changes are now
committed as `8f5b123`; the historical dirty-tree run does not certify that clean
commit or a release tag. See [M1 status](docs/m1-status.md) for exact evidence.

Local parity tests compare default, inspection and mechanical bridge commands,
parameters, defaults, mutation sets, status fields and protocol limits. Several
MCP tools share a wire command. The sidecar exposes 16 tools by default, 19
with inspection alone and 27 with inspection and mechanical tools enabled.

M2 units and annotations passed 440 local tests on 2026-10-02. A fresh
development-tree Python/NX2506 run at base `8f5b123` passed metric/inch MCP
save/reopen, the 20-iteration workflow and process restart. This is dirty-tree
development evidence; see [M2 status](docs/m2-status.md) for artifacts and limits.

On 2026-12-27 the development tree at base `618da9b` passed 584 local tests
with 80.30% coverage including branches. The 27 isolated OCP and USD cases
passed in their dedicated environments. Each NX 2506.4021 bridge passed
25 real-NX tests, including six off-origin profile cases, 20 standard block
iterations and 11 mechanical scenarios. Independent checks of the first STEP
from each bridge confirmed the block geometry and USD scale. See the
[combined regression](docs/m2-status.md) and [panel checks](docs/gui-bridge.md#december-2026-development-checks).
The clean-candidate matrix remains open.

---

## Q4 2026

### M1 — `0.2.0`: certified foundation

**Goal:** the existing 16 tools pass a fresh acceptance run on a tagged commit,
through each bridge, on at least one supported NX build.

- [x] Python bridge: take the same `bridge.lock` as the C# bridge, use a per-writer temporary descriptor, refuse a live descriptor with the invalid-token probe (#9)
- [x] Canonical `run_journal <journal>` launch in README, `real-nx.yml` and restart tests (#8); configurable switches deferred by the maintainer (see [M1 status](docs/m1-status.md))
- [x] Hosted-CI parity check between `nx_bridge.py` and `NxMcpGuiBridge.cs` (#9)
- [x] `nx_status` reports `bridge_implementation` (additive; protocol stays v1)
- [x] Runtime probe writes a versioned evidence JSON: NX release and build, embedded Python, bridge, accepted `run_journal` switches, commit, OS (#9)
- [ ] Fresh acceptance + restart at the release candidate: Python batch on NX2506
- [ ] Fresh acceptance + restart at the release candidate: C# GUI on NX2206
- [x] `CONTRIBUTING.md`, PR template with an evidence section, NX validation-report issue form, `SECURITY.md`
- [x] `RELEASE.md` checklist and `CHANGELOG.md`
- [ ] Complete the release matrix and tag `v0.2.0`

**Parity check scope:** command names; required parameters and optional defaults;
mutation set (it decides undo marks and rollback); protocol version, 1 MiB message
limit and 5 s receive deadline; `CERTIFIED_TOOL_NAMES`. The check must fail loudly
when it cannot parse the C# source, so a refactor cannot silently disable it.

**Exit criteria**

- Evidence JSON and JUnit reports exist for both cells above, at the same tag.
- Adding a command to one bridge only fails hosted CI.
- A contributor on another NX build can reproduce the run from documentation alone.
- The version moves from `0.2.0.dev0` to `0.2.0` only after all of the above.

### M2 — `0.3.0`: the verification loop

**Goal:** an agent can check numerically, through MCP alone, that a sketch/extrude
produced the intended solid.

**Contract first.** The [inspection contract](docs/inspection-contract.md)
defines the following for opt-in development:

- the units of returned values;
- the coordinate system;
- exact or approximate bounding box;
- tolerances;
- accepted ID kinds;
- error codes.

The 0.1 implementations in `tools/measure.py` and `tools/feature_tree.py` are
reference material, not the contract.

- [x] Adopt the inspection contract for opt-in implementation
- [ ] Complete public design review before default promotion
- [x] Part units: `units` added to `nx_status` in both bridges; counts use existing list tools (see [M2 validation status](docs/m2-status.md))
- [x] Implement `nx_get_bounding_box`, `nx_measure_volume` and `nx_measure_distance` in both bridges
- [x] Verify the standard block through Python MCP and check rotated WCS behavior in the C# executor
- [x] Run the numeric MCP acceptance through the interactive C# GUI bridge on NX 2506
- [x] Opt-in `real_smoke` asserts `20 × 10 × 12.5 mm`, `2500 mm³`, one body and rejects a 13 mm extrusion
- [x] Independent check of the first exported STEP in an isolated OCP environment
- [x] MCP tool annotations (`readOnlyHint`, `destructiveHint`) on every certified tool
- [x] [Modeling skill](skills/nx-modeling/SKILL.md) verifies dimensions and volume
- [x] [GUI session skill](skills/nx-gui-session/SKILL.md) covers shared work parts, state directories, undo and dialogs (#9)
- [x] [NX2206 compatibility](docs/compat/nx2206.md) documents observed behaviour and workarounds (#9)

Part units now come from `nx_status.units`; the modeling skill converts requested
dimensions to native units. Older bridges return `null` and still require unit
confirmation. Set `NX_MCP_ENABLE_INSPECTION=1` on the sidecar with an updated
bridge to expose 19 tools. The default remains 16.

**Exit criteria**

- The canonical block is created and verified end to end through MCP on real NX.
- Real-NX acceptance fails on a wrong dimension, not only on a missing file.
- Every measurement result carries an explicit unit.

---

## H1 2027 outlook

Direction only. Order may change with evidence and contributor interest.

**`0.4` — core mechanical features.** Promotion order:

1. sketch arc and circle;
2. hole;
3. fillet and chamfer;
4. linear and circular pattern;
5. revolve;
6. boolean operations.

Development evidence on 2026-12-26 at dirty base `618da9b` covers sketch
arcs and circles, plain vertical holes, a single vertical block edge,
linear/rectangular and circular groups of independent holes, 360° revolve
and two-body Booleans. [Scope, limits and acceptance](docs/mechanical.md)
apply to these opt-in tools. The group operations create independent
features under one undo mark. Associative NX patterns remain open.

Each group gets a tracking issue and lands in both bridges together. Each group is
verified with the `0.3` measurement tools. Target workflows: a plate with patterned
holes, a revolved shaft, a bracket with fillets and holes.

**`0.5` — parametric editing.**

The [linked plate workflow](docs/gui-bridge.md#linked-plate-dimensions) supports
five named dimensions on the current unsaved plate. A length change from 120
to 160 mm moved the four hole centers to (±68, ±28) mm at constant 12 mm
margin. A manual thickness change invalidated the old plan. General feature
editing and persistent version history remain open.

- List, read and update expressions.
- Edit supported feature parameters, and report regeneration failures explicitly.
- A model revision token, so an agent notices that a human edited the part in the GUI
  and re-inspects before its next mutation.

**Scenario suite.** Grows out of `real_smoke`. Each scenario is a task statement plus
deterministic geometry assertions, like SWE-bench's hidden tests. Checks include
bounding box, volume, body/feature/hole counts and hole positions. Assertions run in
the real-NX workflow. An LLM judge never replaces a check NX or the STEP can answer.

**Surface scaling**, once the certified surface passes about 30 tools:

- tool groups the client enables (compare the GitHub MCP server's toolsets, and the
  compact profile explored in #5);
- read-only MCP resources for session and part state;
- view capture, GUI bridge first.

**Later / exploration:** assembly inspection before assembly mutation; drawings and
PMI; additional NX builds as contributors bring runners.

---

## Capability maturity

"Implemented", "tested" and "certified" are different claims. This table makes the
levels explicit. The idea is borrowed from Kubernetes' alpha → beta → GA feature
graduation.

| Level | Where | Requires | Exposed |
| --- | --- | --- | --- |
| Legacy | `tools/` | nothing beyond mock tests | `NX_MCP_ENABLE_EXPERIMENTAL=1`, both processes |
| Preview *(proposed, RFC 3)* | certified modules | typed contract, fake-NX and failure-path tests, both bridges, parity check | opt-in flag, both processes |
| Certified | default `tools/list` | the above + real-NX acceptance with numeric assertions on a supported build, docs | default |

The current rule: a tool is certified only when both bridges implement the same
contract. The sidecar advertises one list whichever bridge is connected. A tool
missing from one bridge would be listed and then fail.

---

## Open decisions and RFCs

| # | Question | Target | Status |
| --- | --- | --- | --- |
| 1 | Bridge parity model: two hand-written executors checked by CI, a shared command manifest, or capability negotiation at handshake | Q4 | open |
| 2 | Measurement contract (units, coordinate system, exactness, tolerances) | before default promotion | [Implemented for opt-in use](docs/inspection-contract.md) and tested through both bridges on NX 2506. Public review remains open. |
| 3 | Preview tier: separate flag, or promotion inside the implementing PR | Q4 | open |
| 4 | Supported NX builds for `0.2.0` (proposal: NX2206 both bridges, NX2506 Python batch) | M1 | open |
| 5 | Decomposing #5 into reviewable PRs along agreed boundaries | Q4 | open |
| 6 | Model revision / human-edit detection | H1 2027 | later |
| 7 | Tool groups, profiles and MCP resources | H1 2027 | later |

RFCs are ordinary issues titled `[RFC] …`. An accepted RFC sets direction.
Implementation is tracked in normal issues and PRs.

---

## How we work

- **Contract first.** New certified tools, bridge protocol changes, or more than about
  500 lines of non-test code need an issue or RFC before the PR. Very large PRs will
  be split along agreed boundaries before review.
- **Evidence in every NX-facing PR:**
  - NX release and build;
  - bridge implementation;
  - commit;
  - the commands that were run;
  - results.

  The PR template asks for this.
- **Real-NX CI runs only trusted refs** on the maintainer's self-hosted runner, never
  PR code. Contributors running their own NX installations submit evidence through the
  validation-report form. These reports are informative, not required checks. We keep
  test failures separate from runner or licence problems.
- **AI-assisted contributions are welcome.** Say so in the PR. The human author stays
  accountable for every line and must have actually run the validation they report.
- **Clean-room documentation.** Skills and docs are written in contributors' own words
  and validated on real NX. Nothing is transcribed from Siemens documentation or
  videos. The repository and CI artifacts never contain NX binaries or assemblies,
  licence files, tokens, descriptors or customer parts.
- **Labels:** `area/{bridge,gui,tools,inspection,compat,skills,ci,docs}`,
  `kind/{bug,feature,rfc}`, `real-nx-required`, `help wanted`, `good first issue`.
- **Review:** we aim for a first response within three working days. Ping after a week.

---

## Help wanted 🙋

| Area | Example work | Needs real NX |
| --- | --- | --- |
| Launch compatibility | configurable `run_journal` arguments (#8) | to verify |
| Bridge parity | contract drift test across Python and C# | no |
| Status | `bridge_implementation`, units in status or part info | for certification |
| Inspection | bounding box, volume, distance in both bridges | for certification |
| Independent validation | STEP-side geometry checks outside NX | no |
| MCP polish | tool annotations on the certified surface | no |
| Compatibility evidence | acceptance on NX2506 GUI, NX2606, other builds | yes |
| Skills | GUI-session skill, recovery walkthroughs from real work | strongly preferred |

Comment here or on the linked issue before starting substantial work, so that two
people do not build the same thing.

---

## Not now

- **Full NXOpen coverage.** The surface is designed around verifiable agent workflows,
  not API breadth.
- **Arbitrary Journal or code execution as a way to add capabilities.** It remains an
  explicit, disabled-by-default escape hatch.
- **Remote or network-exposed bridges.** The security model is loopback plus a
  per-session token.
- **Teamcenter-managed sessions (`run_journal -pim`).** Native parts only.
- **CAM and CAE.** Also broad assembly or drawing automation before the part-level
  verification loop is done.

---

## What we report at each refresh

| Metric | Now | End of Q4 target |
| --- | --- | --- |
| Certified tools | 16 | 20–21 |
| Bridge × NX build cells with fresh evidence at a release tag | 0 | ≥ 2 |
| Commands covered by the automated parity check | 16 | all certified |
| Acceptance scenarios with numeric geometry assertions | 0 | ≥ 1 (canonical block) |
| First review response | unmeasured | ≤ 3 working days |

---

<details>
<summary>Practices borrowed from other projects</summary>

| Practice | From | Here |
| --- | --- | --- |
| Quarterly pinned roadmap issue, retrospective first, 🙋 help wanted | vLLM | this issue |
| Alpha → beta → GA graduation criteria | Kubernetes KEPs | Capability maturity |
| Preview mode before stabilization | Ruff / uv | proposed Preview tier |
| `[RFC]` issue before large changes | vLLM, PyTorch RFCs | Open decisions, contract first |
| Vendor hardware CI: non-required, failure classes, never run PR code | SGLang MLU backend | contributor NX evidence |
| AI-assisted contribution disclosure and accountability | vLLM, Transformers | How we work |
| Task + hidden deterministic tests | SWE-bench | scenario suite |
| Toolsets to keep large tool surfaces usable | GitHub MCP server | surface scaling |

</details>
