# TraceRoute benchmark

A hundred bitwarden/server PRs in ten draws of ten (the `# draws` comments in `prs.tsv`). Each had at least 15 changed
lines of non-test, non-migration C#. Each PR's expected ingress was worked out by hand.
- Draws 1-4: merged 2026-11-08 to 2026-12-09. The first draw's labels were checked against the tool's output where
  the two disagreed; draws 2-4 were seeded (`random.seed(20261208)`, `20261209`, `20261210` over the eligible PRs
  not already drawn, Aspire and comment-only PRs excluded, at most three PAM PRs) and blind.
- Draws 5-10: merged 2026-08-03 to 2026-11-06, seed `20261211`, blind.

Blind means every expected file was written before its author saw TraceRoute's output, and nothing was added
afterwards just because the tool listed it. The labelling brief, given to every labeller, is `LABELLING.md`. It fixes
the rules:
- A route reached only through model binding, serialization, an attribute, a constructor with logic, SQL or a
  framework callback counts, tagged with a comment saying which. A constructor change that only adds, removes or swaps
  injected dependencies reaches nothing: DI validation catches a broken registration (rule since 2026-12-10; every
  label was brought in line with it, see "Label changes" below).
- A changed stored procedure, function, view or table reaches routes through the Dapper method that names it
  (`# via SQL`). A Migrator script or EF migration that only mirrors a `src/Sql` change adds nothing.
- Middleware is one entry point (`entry X.Invoke  [middleware]`), not every route in the host. It runs on every
  request, but whether a request takes the changed branch depends on runtime data, so no route list is right.
- Conventional routes use ASP.NET's runtime action names, without the `Async` suffix.

## Suites, results and label changes

- **Tuning set**: `prs.tsv` and `expected/` here. Fixes are found by reading its failures (`score.py --details`), so its
  scores flatter the tool.
- **Holdout**: `holdout/prs.tsv` and `holdout/expected/`, scored with `run.sh <server> <out> benchmark/holdout`. Nobody reads why
  a holdout PR fails: `score.py` prints only its totals and refuses `--details`, and no fix may come from its outputs.
  It's the honest number. To learn from it, spend it on purpose: move its PRs into the tuning set in a commit that says
  so, and draw a new holdout.
- **New draws**: labelled blind, then scored once before anyone looks at a failure. That first score goes in the
  history as its own row; only then do its tuning PRs get read.
- **Results**: every history row keeps its per-PR scores in `results/<date>-<suite>-<tool commit>.tsv` (`run.sh` writes
  `<out>/scores.tsv`; copy it there). `compare.py old.tsv new.tsv` lists the PRs that moved between two runs.
- **Label changes**: a label is never edited to match the tool. An edit adds `# changed <date>: <why>; prompted by
  TraceRoute's output: yes|no` under the file's confidence line, and is committed on its own (see `LABELLING.md`).

```sh
# a dedicated server worktree that contains the PRs' commits; run.sh checks each one out and restores as needed
git -C ~/source/server worktree add --detach /tmp/server-bench origin/main

benchmark/run.sh /tmp/server-bench /tmp/bench-out
# or four at a time, for accuracy only: the runs compete for CPU, so their times are inflated
JOBS=4 benchmark/run.sh /tmp/server-bench /tmp/bench-out
# the holdout: totals only
JOBS=4 benchmark/run.sh /tmp/server-bench /tmp/holdout-out benchmark/holdout
python3 benchmark/score.py benchmark /tmp/bench-out --details
```

macOS deletes files under `/tmp` that nobody has read for 3 days, a repo's `.git` included (2026-12-14: the bench
checkout lost its `.git`, and the `-jobN` clones that borrow its objects broke with it). Make every checkout borrow
from the source repo (`git clone --shared --no-checkout ~/source/server <dir>`), or keep it outside `/tmp`.

Runs are in CI mode: like a CI job after its build, each PR's commit is checked out and `<commit>^ <commit>` traced,
so only the base side is overlaid. Only TraceRoute's run is timed, not the checkout or restore. Results before
2026-12-09's CI-mode switch overlaid every PR on one later `main`, which overstated times 2-3×.

- `prs.tsv`: PR number, squash-merge commit, title. Each run traces `<commit>^..<commit>` and writes the text
  (`pr-<n>.stdout.txt`, with `-v`) and the JSON (`pr-<n>.json`). `score.py` scores the JSON, the CI contract.
- The `untraced` column counts what the tool couldn't account for, and the last line says on how many PRs CI would
  therefore widen its selection. Lower is better as long as recall holds; it's the measure of how useful the tool is
  in CI, since a widened selection is the full run the tool exists to avoid.
- `expected/pr-<n>.txt`: one item per line, and `#` starts a comment. Each file's first line gives its confidence.
  - `VERB /template  [Host]`: a controller route, in TraceRoute's header format.
  - `minimal-api VERB /template  [Host]`: a minimal-API route, scored like a controller route (since 2026-12-11).
  - `entry Class.Member  [kind]` or `entry Class.Member  [kind, Host]`: a non-HTTP entry point (hosted service,
    IdentityServer, startup, CLI, minimal API, middleware; `Quartz job` lines in older labels aren't scored). Name the host when the same member exists in several hosts
    (`Startup.ConfigureServices`).

## Caveats

- For #8851 and #8852, the controller routes are TraceRoute's own hits with the false positives removed, then spot
  checked. They measure precision well, but they can't show routes the tool never found.
- #8994's routes are reached by attributes applied to action parameters, not by calls.
- Timings vary with what else the machine is doing. One run had several PRs take 200 to 1,600 s; a rerun of each took
  16 to 46 s with byte-identical output. Rerun an outlier before reading anything into it.
- #9021 counts keyed dispatch at runtime: `SavePolicyCommand` picks a handler by policy type, and the callers that
  pass a constant type that never selects the changed handler are left out. A purely static trace includes them, so
  those 2 routes and 1 job count as false hits.
- Minimal-API mapper entries are written without a host. TraceRoute labels them with the library that declares them
  (`Pam`), not the host that maps them (`Api`).
- Entry-point lists are partial for the mail PRs, and `startup` and `CLI` entries are coarse. Treat an "extra" entry
  point as something to look at, not as a failure.

## Results

| Date | Change | Routes ok/missed/false | Precision | Recall | Entries ok/missed/extra | Slowest PR | Suite run (expected) |
|---|---|---|---|---|---|---|---|
| 2026-12-08 | Baseline (test/generated-code skipping only) | 278/87/1053 | 21% | 76% | 0/34/0 | 517 s (#8851) | - |
| 2026-12-08 | Own reference search, generic type-argument tracking, conventional routes, derived-controller actions, entry points | 355/10/0 | 100% | 97% | 27/7/22 | 49 s (#8834) | - |
| 2026-12-08 | Same tool, second draw added (20 PRs) | 476/32/2 | 100% | 94% | 54/7/26 | 49 s (#8834) | - |
| 2026-12-08 | Walk continues past actions (callers that are actions), `nameof` isn't a call | 498/10/2 | 100% | 98% | 54/7/26 | 45 s (#8834) | - |
| 2026-12-09 | Attribute usages are callers of the attribute's members | 508/0/2 | 100% | 100% | 54/7/26 | 51 s (#8898) | - |
| 2026-12-09 | Same tool, third draw added (30 PRs) | 590/0/4 | 99% | 100% | 65/8/26 | 51 s (#8898) | - |
| 2026-12-09 | Same tool, fourth draw added (40 PRs) | 773/0/33 | 96% | 100% | 99/11/31 | 66 s (#8836) | - |
| 2026-12-09 | CI mode, draws 1-10 (100 PRs), before the changes below | 1753/119/3110 | 36% | 94% | 244/33/336 | 34 s (#8915) | - |
| 2026-12-09 | CI mode, 100 PRs: EF model mapping, SQL comments and added columns, no source generators ([per PR](results/2026-12-09-tuning-ef-sql.tsv)) | 1823/49/1682 | 52% | 97% | 246/31/224 | 27 s (#8750) | - |
| 2026-12-09 | CI mode, 100 PRs: fewer widenings (dead types, scanning, files traced by path, controller types) ([per PR](results/2026-12-09-tuning-5234738.tsv), `JOBS=4`) | 1823/49/1640 | 53% | 97% | 248/29/296 | 25 s (#8750) | - |
| 2026-12-10 | First blind score, draw 11: 35 new PRs from the same window ([per PR](results/2026-12-10-tuning-5234738.tsv), `JOBS=4`) | 594/94/966 | 38% | 86% | 71/22/136 | 44 s | - |
| 2026-12-10 | First blind score, draw 12: 35 PRs from before it (Apr-Jul) | 718/140/538 | 57% | 84% | 86/9/60 | 30 s | - |
| 2026-12-10 | **Holdout**, 30 PRs, totals only ([per PR](results/2026-12-10-holdout-5234738.tsv), `JOBS=4`) | 497/61/1010 | 33% | 89% | 74/14/141 | 38 s | - |
| 2026-12-10 | Labels: constructor rule (dependency-only changes reach nothing), same tool, all 170 tuning PRs ([per PR](results/2026-12-10-tuning-5234738-ctor-labels.tsv)) | 2637/111/3642 | 42% | 96% | 398/59/499 | 56 s | - |
| 2026-12-10 | Same, holdout ([per PR](results/2026-12-10-holdout-5234738-ctor-labels.tsv)) | 412/59/1095 | 27% | 87% | 73/14/142 | 38 s | - |
| 2026-12-10 | Tool: dependency-only constructor changes ignored, 170 tuning PRs ([per PR](results/2026-12-10-tuning-554cddb.tsv), `JOBS=4`) | 2637/111/3008 | 47% | 96% | 398/59/453 | 40 s | - |
| 2026-12-10 | Same, holdout ([per PR](results/2026-12-10-holdout-554cddb.tsv), `JOBS=4`) | 412/59/1045 | 28% | 87% | 73/14/141 | 37 s | - |
| 2026-12-10 | Performance: project cache, batched git reads, server GC, ReadyToRun; serial, same scores per PR ([per PR](results/2026-12-10-tuning-perf.tsv)) | 2637/111/3008 | 47% | 96% | 398/59/453 | 12 s (median 9 s) | - |
| 2026-12-10 | Labels: DI-registration rule, same tool as above, 170 tuning PRs ([per PR](results/2026-12-10-tuning-perf-di-labels.tsv)) | 2734/135/2911 | 48% | 95% | 262/58/589 | 12 s | mean 39%, median 13% (9%) |
| 2026-12-10 | Same, holdout ([per PR](results/2026-12-10-holdout-554cddb-di-labels.tsv)) | 414/57/1043 | 28% | 88% | 59/14/155 | 37 s | mean 56%, median 80% (10%) |
| 2026-12-10 | Tool: DI registrations and scanned types reach their service's callers, not startup (8e39c7e), 170 tuning PRs ([per PR](results/2026-12-10-tuning-8e39c7e.tsv), `JOBS=4`) | 2761/108/3265 | 46% | 96% | 259/61/483 | 28 s | mean 26%, median 1% (9%) |
| 2026-12-10 | Same, **holdout** ([per PR](results/2026-12-10-holdout-8e39c7e.tsv), `JOBS=4`): silent misses 0 to 10 | 414/57/1043 | 28% | 88% | 59/14/121 | 18 s | mean 34%, median 14% (10%) |
| 2026-12-10 | First blind score, draw 13: 30 new tuning PRs, same tool | 609/3/426 | 59% | 100% | 19/0/51 | 18 s | mean 25%, median 1% (5%) |
| 2026-12-10 | First blind score, holdout c-d: 20 new holdout PRs, same tool | 194/0/791 | 20% | 100% | 11/6/92 | 18 s | mean 22%, median 13% (1%) |
| 2026-12-10 | Same tool, all 200 tuning PRs ([per PR](results/2026-12-10-tuning-8e39c7e-200.tsv)) | 3370/111/3691 | 48% | 97% | 278/61/534 | 28 s | mean 26%, median 1% (8%) |
| 2026-12-10 | Same tool, all 50 holdout PRs ([per PR](results/2026-12-10-holdout-8e39c7e-50.tsv)) | 608/57/1834 | 25% | 91% | 70/20/213 | 18 s | mean 29%, median 13% (7%) |
| 2026-12-10 | Tool: serializers read public properties code also reads; type-parameter receivers narrow (fae0032), 200 tuning PRs ([per PR](results/2026-12-10-tuning-fae0032.tsv), `JOBS=4`) | 3371/110/3699 | 48% | 97% | 278/61/534 | 21 s | mean 26%, median 1% (8%) |
| 2026-12-10 | Same, holdout, 50 PRs ([per PR](results/2026-12-10-holdout-fae0032.tsv), `JOBS=4`) | 608/57/1834 | 25% | 91% | 70/20/213 | 21 s | mean 29%, median 13% (7%) |
| 2026-12-10 | Holdout a-d spent into tuning (250 PRs); #9023's label drops 10 constructor-only routes; 14 labels gain `GET /config` (feature-flag-key rule), same tool ([per PR](results/2026-12-10-tuning-fae0032-250.tsv), `JOBS=4`) | 3979/170/5533 | 42% | 96% | 348/81/747 | 26 s | mean 26%, median 2% (8%) |
| 2026-12-10 | First blind score, **holdout e-f**: 50 new holdout PRs, same tool ([per PR](results/2026-12-10-holdout-ef-fae0032.tsv), `JOBS=4`) | 1146/39/1871 | 38% | 97% | 39/18/224 | 18 s | mean 28%, median 2% (5%) |
| 2026-12-10 | Tool: a call on a parameter only reaches callers that can pass the walked type (8ce84d4), 250 tuning PRs ([per PR](results/2026-12-10-tuning-8ce84d4.tsv), `JOBS=4`) | 3979/170/5387 | 42% | 96% | 348/81/730 | 21 s | mean 26%, median 2% (8%) |
| 2026-12-10 | Same, holdout ([per PR](results/2026-12-10-holdout-8ce84d4.tsv), `JOBS=4`) | 1146/39/1869 | 38% | 97% | 39/18/224 | 21 s | mean 28%, median 2% (5%) |
| 2026-12-10 | Refactor: each rule of the trace a methodology class, routes record `needs`/`uses` (18f1993); JSON identical apart from those; summed 3299 s against 3165 (tuning, +4%) and 651 against 661 (holdout) ([tuning](results/2026-12-10-tuning-18f1993.tsv), [holdout](results/2026-12-10-holdout-18f1993.tsv), `JOBS=4`) | 3979/170/5387 | 42% | 96% | 348/81/730 | 22 s | mean 26%, median 2% (8%) |
| 2026-12-10 | Performance: the project cache survives added and deleted C# files (e32421c), empty cache at start: 36 of 250 tuning and 29 of 50 holdout PRs hit, 4-5 s against 13-14 s; JSON identical; summed 3010 s (tuning) and 456 s (holdout) against 3299 and 651 ([tuning](results/2026-12-10-tuning-e32421c.tsv), [holdout](results/2026-12-10-holdout-e32421c.tsv), `JOBS=4`) | 3979/170/5387 | 42% | 96% | 348/81/730 | 25 s | mean 26%, median 2% (8%) |
| 2026-12-10 | Same tool at `JOBS=6`: no faster (wall 15:28 against 15:34 for tuning, 2:59 against 2:51 for holdout), median PR 17 s, free memory down to 87 MB of 36 GB, and six caches warming instead of four ([tuning](results/2026-12-10-tuning-e32421c-jobs6.tsv), [holdout](results/2026-12-10-holdout-e32421c-jobs6.tsv)) | 3979/170/5387 | 42% | 96% | 348/81/730 | 33 s | mean 26%, median 2% (8%) |
| 2026-12-10 | Tool: feature-flag keys reach `IFeatureService.GetAll`; run with `--show-filtered-out` (9e739d0). `FlagKey` 8 found, 0 false; the narrowings cut no expected route and removed 553 false ones (ClosedWorld 108, Parameter 146, Receiver 299); the second walk cost 0.4% ([per PR](results/2026-12-10-tuning-9e739d0.tsv), `JOBS=4`) | 3987/162/5387 | 43% | 96% | 348/81/730 | 25 s | mean 26%, median 2% (8%) |
| 2026-12-10 | Same, holdout, totals only: `FlagKey` 3 found, 0 false; narrowings cut none and removed 92 ([per PR](results/2026-12-10-holdout-9e739d0.tsv), `JOBS=4`) | 1149/36/1869 | 38% | 97% | 39/18/224 | 27 s | mean 28%, median 2% (5%) |
| 2026-12-10 | Tool: constants listed by reflection (`typeof(T).GetFields`) reach their readers (`ReflectedFields`, 8d04541): 5 found, 0 false, silent misses 4 to 0 (the fourth, #8873's `POST /jobs/run/{jobName}`, left its label by the user's decision). A rule for jobs triggered by type (`RunByType`) found that 1 and added 12 false, and hid Identity's startup from 8 PRs (see the next row); dropped ([per PR](results/2026-12-10-tuning-8d04541.tsv), `JOBS=4`) | 3992/156/5387 | 43% | 96% | 348/81/730 | 23 s | mean 26%, median 2% (8%) |
| 2026-12-10 | Same, holdout, totals only ([per PR](results/2026-12-10-holdout-8d04541.tsv), `JOBS=4`) | 1149/36/1869 | 38% | 97% | 39/18/232 | 24 s | mean 30%, median 2% (5%) |
| 2026-12-10 | Tool: an entry point some path reaches without passing another one is reported, not only when the first path found does (7197751). 4 entries that path order hid come back, all unlabelled: Api's startup in #8915 (beside Billing's, through the same `UserService` registration) and `MapPamEndpoints` in #8647, #8703, #8969 ([per PR](results/2026-12-10-tuning-7197751.tsv), `JOBS=4`) | 3992/156/5387 | 43% | 96% | 348/81/734 | 25 s | mean 27%, median 2% (8%) |
| 2026-12-10 | Same, holdout, totals only: unchanged ([per PR](results/2026-12-10-holdout-7197751.tsv), `JOBS=4`) | 1149/36/1869 | 38% | 97% | 39/18/232 | 25 s | mean 30%, median 2% (5%) |
| 2026-12-11 | Tool: precision rules that need no framework knowledge (877b4d4, 64caaa4): a new non-unique index reaches nothing (#8933: 520 false routes, Api's whole suite); nor does `[Obsolete]` (#7868: 360); an entity reaches what reads its `DbSet`, not every use of the context (#8969: 540); a call to, or a rename of, a registration helper of the same project is its registrations (#7534, #7676: no longer Api's whole suite). Two expected routes of #7732 were only found through its index change; the label lists them for `_Layout.cshtml`, which the Admin host-wide entry still covers. A first run crashed on 14 PRs (a helper in another project); fixed before this one ([per PR](results/2026-12-11-tuning-64caaa4.tsv), `JOBS=4`) | 3990/158/4173 | 49% | 96% | 348/81/653 | 25 s | mean 26%, median 2% (8%) |
| 2026-12-11 | Same, holdout, totals only: unchanged ([per PR](results/2026-12-11-holdout-64caaa4.tsv), `JOBS=4`) | 1149/36/1869 | 38% | 97% | 39/18/232 | 25 s | mean 30%, median 2% (5%) |
| 2026-12-11 | Tool: a member that overrides or implements one of ASP.NET Core Identity's runs where the solution calls the Identity methods that call it, read from Identity's IL (56ff8b5). Api's whole suite runs on 10 fewer PRs (half or more of the suite: 58 to 48 PRs); #8510 finds all 32 of its expected routes (was 12, the rest only covered host-wide). No PR lost an expected route or entry. The 320 more false routes are real callers of the Identity methods that run the change; #8525 gained Admin and Sso through a Razor link to `LoginController.Index` (Razor is out of scope) ([per PR](results/2026-12-11-tuning-56ff8b5.tsv), `JOBS=4`) | 4012/136/4493 | 47% | 97% | 348/81/590 | 24 s | mean 23%, median 2% (8%) |
| 2026-12-11 | Same, holdout, totals only: same routes and entries found, suite share down ([per PR](results/2026-12-11-holdout-56ff8b5.tsv), `JOBS=4`) | 1149/36/1986 | 37% | 97% | 39/18/197 | 27 s | mean 23%, median 2% (5%) |
| 2026-12-11 | Tool: a type named in a registration of a solution service (a type argument too, not only the registered type) and the code of its factory lambda reach what calls the service; a view's `asp-action` link no longer makes the linked action run where the view renders (db9df9f). No PR lost an expected route or entry. Api's whole suite runs on 2 fewer PRs (#9022: 7 hosts to none); Razor links were 90 of 99 host-wide Admin/Sso entries. #7898 gains 510 false routes through `GlobalSettings`' registration ([per PR](results/2026-12-11-tuning-db9df9f.tsv), `JOBS=4`) | 4012/136/5019 | 44% | 97% | 348/81/555 | 40 s | mean 20%, median 1% (8%) |
| 2026-12-11 | Same, holdout, totals only: same routes and entries found ([per PR](results/2026-12-11-holdout-db9df9f.tsv), `JOBS=4`) | 1149/36/1986 | 37% | 97% | 39/18/178 | 24 s | mean 19%, median 1% (5%) |
| 2026-12-11 | Tool: a registered `AuthorizationHandler<TRequirement>` reaches where its requirement type comes from, not its registration's startup (9381c08). 25 more expected routes found (#8647: 17, #7443, #7476, #8422, #8802: 2 each), none lost; Api's or others' whole suite on 3 fewer PRs (#8422, #8802: 80% of the suite to 6% and 13%; #8034 99% to 66%). Times inflated: eight labelling agents shared the machine ([per PR](results/2026-12-11-tuning-9381c08.tsv), `JOBS=4`) | 4037/111/5079 | 44% | 97% | 348/81/540 | 89 s | mean 19%, median 1% (8%) |
| 2026-12-11 | Same, holdout, totals only: 13 more routes found, silent misses 2 to 4 ([per PR](results/2026-12-11-holdout-9381c08.tsv), `JOBS=4`) | 1162/23/2006 | 37% | 98% | 39/18/167 | 28 s | mean 19%, median 1% (5%) |
| 2026-12-11 | Draw 14 (100 PRs merged 2026-04 to 2026-12), **first blind score**, same tool (9381c08), scored before any failure was read; the old holdout e-f joined the tuning set (2026-12-11, `# draw spent holdout e-f`) ([per PR](results/2026-12-11-tuning-draw14-9381c08.tsv), `JOBS=4`) | 1344/57/4079 | 25% | 96% | 138/25/455 | 34 s | mean 27%, median 3% (9%) |
| 2026-12-11 | Same tool, all 400 tuning PRs: 8 silent misses (4 of them draw 14's), widen on 23 | 6543/191/11164 | 37% | 97% | 525/124/1162 | 37 s | mean 21%, median 1% (8%) |
| 2026-12-11 | Holdout g (50 new PRs, same window), **first blind score**, totals only: 18 silent misses, widen on 9 of 50. Checking the label format, a few of its label lines were printed (labels, not the tool's failures) ([per PR](results/2026-12-11-holdout-g-9381c08.tsv), `JOBS=4`) | 1179/33/3539 | 25% | 97% | 69/14/350 | 28 s | mean 31%, median 2% (10%) |
| 2026-12-11 | Scoring change: minimal-API routes (`minimal-api` label lines) count as routes, and 5 labels follow the Swagger rule (`LABELLING.md`). Same tool (9381c08), all 400 tuning PRs rescored: it reported no minimal-API routes, so 561 more misses, 277 of them silent ([per PR](results/2026-12-11-tuning-9381c08-rescored.tsv)) | 6543/752/11164 | 37% | 90% | 518/131/1169 | 37 s | mean 21%, median 1% (7%) |
| 2026-12-11 | Same, holdout g, totals only ([per PR](results/2026-12-11-holdout-g-9381c08-rescored.tsv)) | 1179/58/3539 | 25% | 95% | 67/16/352 | 28 s | mean 31%, median 2% (8%) |
| 2026-12-11 | Tool (b40b114): a minimal-API handler lambda is its route with its groups' prefixes, in the executable that maps it; Swagger generation reaches the host's Swagger document; an added parameterless or `[JsonConstructor]` constructor isn't a dependency change (#7845); deserialization writes properties (#8538); Migrator drops and index scripts mirror the database project; `*.example` files aren't shipped; AutoMapper profiles reach what maps their types. No PR lost an expected route or entry. Silent misses 285 to 28; widen on 23 to 10 PRs. #8002's 5 silent misses were covered by widening before: its label lists `RemoveOrganizationFromProvider` and `BusinessUnitConverter.ResetConversion` as deleting organizations, which their code (read at the PR's commit) doesn't; left for the user to judge. Most others were handler lambdas merged into one walk node (fixed after this run, ae00d8f) ([per PR](results/2026-12-11-tuning-b40b114.tsv), `JOBS=4`) | 7071/224/11640 | 38% | 97% | 525/124/1163 | 35 s | mean 19%, median 1% (7%) |
| 2026-12-11 | Same, holdout g, totals only: widen on 9 to 5 PRs ([per PR](results/2026-12-11-holdout-g-b40b114.tsv), `JOBS=4`) | 1205/32/3704 | 25% | 97% | 69/14/358 | 29 s | mean 26%, median 1% (8%) |
| 2026-12-11 | Tool (5c18b75): lambdas and local functions are told apart by their source position (their documentation ID is only their type's, so every handler lambda of a mapper was one walk node). Silent misses 28 to 16 (#8802, #8806, #8913, #8933), #8001 and #8969 found 12 more routes; but **a regression**: a position moves between base and head, so on any PR that adds lines above a lambda every lambda looked rebound, and 21 more PRs selected half or more of the suite (#9025, #8437, #7676: 98%). Fixed next ([per PR](results/2026-12-11-tuning-5c18b75.tsv), `JOBS=4`) | 7100/195/14539 | 33% | 97% | 524/125/1426 | 45 s | mean 24%, median 2% (7%) |
| 2026-12-11 | Same, holdout g, totals only: 14 more routes found and silent misses 18 to 5, with 893 more false routes and the suite share up from 26% to 33%; the next row gives the 14 back, which suggests they came from the over-reach (not read) ([per PR](results/2026-12-11-holdout-g-5c18b75.tsv), `JOBS=4`) | 1219/18/4597 | 21% | 99% | 69/14/413 | 37 s | mean 33%, median 2% (8%) |
| 2026-12-11 | Tool (ae00d8f, after f2f704c and 7d0daec): a lambda's key is its member's and its place among the member's functions, not a source position. Also: `TryAddEnumerable`/`TryAdd`/`Add` of `ServiceDescriptor.Scoped<I, T>()` and an `if` registering in each branch are registrations (#7959: six hosts' suites to none; #7617: seven hosts to one); a removed registration of a framework service whose implementation is gone adds nothing; and a changed authorization handler registration started from the handler's requirement type, which lost #7389's and #8472's labelled `Startup.ConfigureServices` (reverted next). Against b40b114: silent misses 28 to 16, 26 more routes found, none lost ([per PR](results/2026-12-11-tuning-ae00d8f.tsv), `JOBS=4`) | 7097/198/11809 | 38% | 97% | 523/126/1149 | 33 s | mean 18%, median 1% (7%) |
| 2026-12-11 | Same, holdout g, totals only: identical to b40b114 ([per PR](results/2026-12-11-holdout-g-ae00d8f.tsv), `JOBS=4`) | 1205/32/3704 | 25% | 97% | 69/14/358 | 36 s | mean 26%, median 1% (8%) |
| 2026-12-11 | Tool (d8c7f53): a changed authorization handler registration stays host-wide again, per `LABELLING.md` (#7389, #8472 get their startup entries back; #7985 and #8343, whose labels list none, go back to Api's whole suite: the labels disagree, left for the user). Against b40b114: 26 more routes found (#8969: 8, #8802: 7, #8001: 4), none lost; #8871 has 28 more false routes. #8594 and #7732 list 3 fewer routes than with 5c18b75, whose rebinding bug had marked unchanged actions as changed; Sso's whole suite still covers #8594's ([per PR](results/2026-12-11-tuning-d8c7f53.tsv), `JOBS=4`) | 7097/198/11688 | 38% | 97% | 525/124/1151 | 34 s | mean 18%, median 1% (7%) |
| 2026-12-11 | Same, holdout g, totals only: identical to b40b114, 18 silent misses ([per PR](results/2026-12-11-holdout-g-d8c7f53.tsv), `JOBS=4`) | 1205/32/3704 | 25% | 97% | 69/14/358 | 36 s | mean 26%, median 1% (8%) |
| 2026-12-11 | Tool (a85e2f6): a minimal-API mapper that maps nothing and returns its `RouteGroupBuilder` (`MapOrganizationScopedGroup`) selects the routes its calling mappers map on it. #9087: 6 silent misses found; #8658: 4 routes found; nothing else moved ([per PR](results/2026-12-11-tuning-a85e2f6.tsv), `JOBS=4`) | 7107/188/11688 | 38% | 97% | 525/124/1151 | 35 s | mean 18%, median 1% (7%) |
| 2026-12-11 | Same, holdout g, totals only: unchanged ([per PR](results/2026-12-11-holdout-g-a85e2f6.tsv), `JOBS=4`) | 1205/32/3704 | 25% | 97% | 69/14/358 | 31 s | mean 26%, median 1% (8%) |
| 2026-12-11 | Label change, same tool (a85e2f6) rescored: #8002 and #7816 listed 7 routes their code doesn't reach (overloads and repositories confused); #7985 and #8343 left out Api's startup for an `IAuthorizationHandler` registration, which the DI rule keeps host-wide. Prompted by TraceRoute's output (`# changed` lines). Silent misses 10 to 3: #7927 (2, a conditional `[JsonIgnore]`) and #7113 (1, a new enum value binding) are the tool's ([per PR](results/2026-12-11-tuning-a85e2f6-relabelled.tsv)) | 7107/181/11688 | 38% | 98% | 527/124/1149 | 35 s | mean 18%, median 1% (8%) |
| 2026-12-11 | **Label audit** of draw 14: 30 PRs drawn at random (seed 20261212) relabelled blind (brief, three format examples from draws 1-4, server code; no labels, no tool output), every disagreement adjudicated from the code ([verdicts](results/2026-12-11-label-audit-draw14.tsv)). 15 PRs agreed exactly and 3 differed only in format. The original labels missed 20 items on 5 PRs (#8658: 12, a provider requirement handler's fan-out; #8035: 4 obsolete aliases; #9032: 2; #7662: 1; #8818: 1 job) and listed nothing that doesn't belong; the blind labels missed 3 and wrongly listed 31 (#7522: callers of `SaveUserAsync` with `push: false`). 10 host-wide startups (#8520, #8066: a library calling back into the solution: the flag SDK's `IContextBuilder`, `IHttpClientFactory`'s handler) are undecided by the brief and left. The 20 were added (`prompted by TraceRoute's output: no`); the tool already reported all of them. Same tool (a85e2f6) rescored ([per PR](results/2026-12-11-tuning-a85e2f6-audited.tsv)) | 7126/181/11669 | 38% | 98% | 528/124/1148 | 35 s | mean 18%, median 1% (8%) |
| 2026-12-11 | Label change, same tool (a85e2f6) rescored: the project and lock file rule (`LABELLING.md`, the user's decision); #7898 gains the `Main` of MicroBenchmarks, MsSqlMigratorUtility, SeederUtility and Setup, whose lock files resolve new versions (`prompted by TraceRoute's output: no`) ([per PR](results/2026-12-11-tuning-a85e2f6-projectrule.tsv)) | 7126/181/11669 | 38% | 98% | 531/125/1145 | 35 s | mean 18.3%, median 1% (7.7%) |
| 2026-12-11 | Tool (97143fa): a project file that only adds or removes references, or a lock file that only adds or removes packages (or a library's), is `ignored`. Suite share 18.3% to 18.0%: only #7386 (100% to 58%), #7874 (80% to 0) and #8969 (99% to 84%) moved much, since most PRs that touch a project file have another host-wide cause. A test project's build files were sent to tracing instead of `ignored` as test code: #8766 widened on a new test project (fixed after) ([per PR](results/2026-12-11-tuning-97143fa.tsv), `JOBS=4`) | 7126/181/11669 | 38% | 98% | 531/125/1110 | 47 s | mean 18.0%, median 1% (7.7%) |
| 2026-12-11 | Same, holdout g, totals only ([per PR](results/2026-12-11-holdout-g-97143fa.tsv), `JOBS=4`) | 1205/32/3626 | 25% | 97% | 69/14/337 | 38 s | mean 26%, median 1% (8%) |
| 2026-12-11 | Tool (59e8312): an abstract generic's type-parameter calls and `{Table}` templates narrow to its subclasses' constructions (#8001: 399 false routes to 0, suite 94% to 13%; #8640 86% to 38%; #8427 95% to 58%); user-defined conversions are found where values convert (#7375, #8908: whole suite to their labels); `Directory.Build` files are their projects' project file, build-only properties reach nothing (#7868: whole suite to 2%); a hosted service's entries are what it implements; a test project's build files stay test code. Widen on 11 PRs to 6. Regressed: #9022, #8780, #8666, #7500 (+20-40 false routes each): the type-parameter narrowing, now working, met a `this` step that had lost the walked type (fixed in ff16b33) ([per PR](results/2026-12-11-tuning-59e8312.tsv), `JOBS=4`) | 7127/180/10545 | 40% | 98% | 532/124/1006 | 37 s | mean 16.7%, median 1% (7.7%) |
| 2026-12-11 | Same, holdout g, totals only ([per PR](results/2026-12-11-holdout-g-59e8312.tsv), `JOBS=4`) | 1205/32/3321 | 27% | 97% | 69/14/320 | 41 s | mean 25%, median 1% (8%) |
| 2026-12-11 | Scorer and label change, same tool (59e8312) rescored (2d24af2): startup entries match by host (`Program.Main` and `Startup.ConfigureServices` of one host are one selection); an expected startup host the tool doesn't select whole counts as a silent miss (none does); Quartz job entries aren't scored, and jobs' registrations reach nothing (the user's decisions; #7424, #8427, #8808, #8914 lose startup lines, #8999 and #9115 the AppHost) ([per PR](results/2026-12-11-tuning-59e8312-rescored.tsv), `JOBS=4`) | 7127/180/10545 | 40% | 98% | 427/113/787 | 37 s | mean 16.7%, median 1% (7.7%) |
| 2026-12-11 | Same, holdout g, totals only ([per PR](results/2026-12-11-holdout-g-59e8312-rescored.tsv)) | 1205/32/3321 | 27% | 97% | 51/14/238 | 41 s | mean 25%, median 1% (8%) |
| 2026-12-11 | Tool (ff16b33): a call on `this` from a member the walk has no type for yet keeps the member's own type when it derives from the caller's, not the caller's. #9022, #8780, #8666, #7500: 29-73 false routes to 2-7. #7881 loses `POST /Login/Index [Admin]`, found before only through that false token path; Admin runs whole there anyway (`_Layout.cshtml`) ([per PR](results/2026-12-11-tuning-ff16b33.tsv), `JOBS=4`) | 7126/181/10269 | 41% | 98% | 427/113/777 | 39 s | mean 16.6%, median 1% (7.7%) |
| 2026-12-11 | Same, holdout g, totals only ([per PR](results/2026-12-11-holdout-g-ff16b33.tsv), `JOBS=4`) | 1205/32/3321 | 27% | 97% | 51/14/237 | 35 s | mean 25%, median 1% (8%) |
| 2026-12-11 | Tool (725f8f0): Quartz jobs reach nothing (the user's decision): a job type's callers (its registration, so the startup that registers it) are filtered out, and a change that only registers jobs is `ignored`. #8427 and #8808 no longer run Admin's whole suite (57% to 50%, 13% to 2%); nothing lost ([per PR](results/2026-12-11-tuning-725f8f0.tsv), `JOBS=4`) | 7126/181/10269 | 41% | 98% | 427/113/775 | 38 s | mean 16.6%, median 1% (7.7%) |
| 2026-12-11 | Same, holdout g, totals only (run with 19b8a9c, scored without its deleted-route rule, which only changes scoring) ([per PR](results/2026-12-11-holdout-g-725f8f0.tsv), `JOBS=4`) | 1205/32/3321 | 27% | 97% | 51/14/237 | 33 s | mean 25%, median 1% (8%) |
| 2026-12-11 | Tool (19b8a9c, 654c110) and label change: a route the PR deletes is reported with `deleted: true` and CI runs nothing for it; labels don't list one, `score.py` skips marked ones (the user's decision). A first cut compared controllers only and marked 10 live routes deleted (#8605 moved `/alive`, `/now` to `MapGet`; #8134, #8137 moved `/version` into a package's `MapVersionEndpoint`); now a minimal-API mapping or a host that starts calling an outside `Map*` method keeps them. 54 routes on 12 PRs are deleted, all checked against the server and removed from their labels (#8350's 24 deprecated POST aliases, #8891, #8894, #8070...). Selections unchanged otherwise ([per PR](results/2026-12-11-tuning-654c110.tsv), `JOBS=4`) | 7072/181/10269 | 41% | 98% | 427/113/775 | 40 s | mean 16.6%, median 1% (7.6%) |
| 2026-12-11 | Same, holdout g, totals only: 4 listed routes the tool marks deleted, all confirmed gone by an agent reading the server code and removed from 2 labels (totals only) ([per PR](results/2026-12-11-holdout-g-654c110.tsv), `JOBS=4`) | 1201/32/3321 | 27% | 97% | 51/14/237 | 41 s | mean 25%, median 1% (8%) |
| 2026-12-11 | Tool and label change (8d4e7ae): a `[JsonIgnore]` with a condition other than `Always` is still serialized; scanning only counts a base code scans for (the unnamed `OrganizationConnection<T>` reached every repository through `ITableObject`); a new enum value reaches only the code that names it (the user's decision; #7113's label loses `GET /public/policies/{type}`). Silent misses 3 to 0: #7927 finds its 2 (and runs Admin whole, 3% to 15%), #7113's is no longer expected. The scanning fix moves no route elsewhere: it turns some walks into `ignored` dead ends ([per PR](results/2026-12-11-tuning-8d4e7ae.tsv), `JOBS=4`) | 7074/178/10276 | 41% | 98% | 427/113/776 | 36 s | mean 16.6%, median 1% (7.6%) |
| 2026-12-11 | Same, holdout g, totals only: unchanged, 18 silent misses. Holdout g's last row before it's spent ([per PR](results/2026-12-11-holdout-g-8d4e7ae.tsv), `JOBS=4`) | 1201/32/3321 | 27% | 97% | 51/14/237 | 40 s | mean 25%, median 1% (8%) |
| 2026-12-11 | **Holdout g spent** into tuning (450 PRs). Its 18 silent misses were 16 label errors on 3 PRs (#7821: 13 routes through `AuthorizeAsync`, whose only change is in a comment; #7432: 2 routes through `OrganizationService.DisableTwoFactorProviderAsync`, mistaken for `UserService`'s method of the same name; #7864: `GET /Organizations/Edit` is `ANY`) and 2 real misses (#7864: `/migration-cohorts/create`, whose view reads `MigrationPaths.All`, which code reads too, so the Razor rule doesn't fire; Admin pages, out of scope). Same run (8d4e7ae) rescored with the fixed labels ([per PR](results/2026-12-11-tuning450-8d4e7ae.tsv)) | 8276/194/13596 | 38% | 98% | 478/127/1013 | 40 s | mean 17.5%, median 1% (7.7%) |
| 2026-12-11 | **Holdout h**, first blind score: 50 PRs merged 2026-04-01 to 2026-12-11, `draw.py` seed 20261219, none drawn or named in TraceRoute before; labelled blind by 5 agents from `LABELLING.md`, 3 examples from draws 1-4 and the server code. Totals only ([per PR](results/2026-12-11-holdout-h-8d4e7ae.tsv), `JOBS=4`) | 652/24/980 | 40% | 96% | 86/26/107 | 18 s | mean 22%, median 1% (11%) |
| 2026-12-11 | Same, holdout h after a label audit **only where the tool disagreed**: an agent checked the 17 silently missed routes against the server code and fixed 7 label errors on 2 PRs (4 removed, 3 renamed), keeping 10 as real misses; routes the labels may have missed weren't checked, so this leans toward the tool. Totals only ([per PR](results/2026-12-11-holdout-h-8d4e7ae-audited.tsv)) | 655/17/977 | 40% | 97% | 86/26/107 | 18 s | mean 22%, median 1% (11%) |
| 2026-12-12 | Label change: #8203's `POST /organizations/{orgId}/service-accounts` is `{organizationId}`, and its 2 Stripe routes are gone (the call that sends the reverting mail is commented out). Found once #8203 stopped widening. Same run (8d4e7ae) rescored ([per PR](results/2026-12-12-tuning450-8d4e7ae-rescored.tsv)) | 8277/191/13595 | 38% | 98% | 478/127/1013 | 40 s | mean 17.5%, median 1% (7.7%) |
| 2026-12-12 | Tool (5e5ab53): **nothing widens** (11 PRs to 0). A type with no members of its own (Dapper's `InstallationRepository`) is used where it comes from, so its constructor's caller is the type (#7228, #7569, #7898, #8438, #9142; a first cut used its bases' members and ran whole suites on 60 PRs through `ResponseModel`); an exception nothing creates is dead code (#8087, #8090); a type reflection finds comes from code that takes its assembly (`typeof(Program).Assembly`: MicroBenchmarks' benchmark classes, #8328, #9168); a mail template named by a bare string (`"OrganizationUserConfirmed"`) is found (#8131, #8203). Expected routes unchanged ([per PR](results/2026-12-12-tuning450-5e5ab53.tsv), `JOBS=4`) | 8277/191/13605 | 38% | 98% | 478/127/1015 | 40 s | mean 17%, median 1% (7.7%) |
| 2026-12-12 | Same, holdout h, totals only ([per PR](results/2026-12-12-holdout-h-5e5ab53.tsv), `JOBS=4`) | 655/17/979 | 40% | 97% | 86/26/107 | 22 s | mean 21%, median 1% (11%) |
| 2026-12-14 | **Holdout h spent** into tuning (500 PRs). Its 11 silent misses, which an earlier audit kept as real, are 10 routes on #7957 (restore, seat and sponsorship routes reaching a changed `OrganizationUser` procedure through `AutoAddSeatsAsync`) and Api's startup on #8812 (a new registration-helper call in six hosts' startup, five found). Same run (5e5ab53) ([per PR](results/2026-12-14-tuning500-5e5ab53.tsv)) | 8932/208/14584 | 38% | 98% | 564/153/1122 | 40 s | mean 17%, median 1% (8%) |
| 2026-12-14 | **Holdout i**, first blind score: 50 PRs merged 2026-04-01 to 2026-12-14, `draw.py` seed 20261220, none drawn or named in TraceRoute before; labelled blind by 5 agents as holdout h was. Recall 34%, against 96-97% on every earlier holdout's first score. By the labellers' own counts (labels, not the tool's output), #9009 (666 routes, medium confidence) and #7634 (284, low) hold 950 of its 1190 expected routes. 10% of its label routes aren't in `routes.txt` (holdout h: 23%). Totals only ([per PR](results/2026-12-14-holdout-i-5e5ab53.tsv), `JOBS=4`) | 404/786/1632 | 20% | 34% | 73/38/110 | 33 s | mean 17%, median 1% (11%) |
| 2026-12-14 | Label change: two rules (the user's decisions): a table or view change that only adds columns reaches only code that uses a new column; a call to a registrations-only helper, in any project, counts as its registrations. #7957 loses 10 routes that only read a view for emails, #8812 its 6 startup entries. Same run (5e5ab53) rescored: silent misses 13 to 2 (#7864's Razor pages) ([per PR](results/2026-12-14-tuning500-5e5ab53-relabel.tsv)) | 8932/198/14584 | 38% | 98% | 559/152/1127 | 40 s | mean 17%, median 1% (8%) |
| 2026-12-14 | Same, holdout i, after a **second blind label** of its two widest PRs (fresh agents, the brief plus "exact rather than generous" and "a host's startup rather than its routes", the server code only). #9009: the second label is the first's 71 routes plus the same six startup entries; the first's other 595 routes are in Api and Scim, which both list whole. #7634: the first label's 193 extra routes only read `UserView`, which only gains a column, so they're removed under the new rule. Silent misses 184 to 0; the 602 routes still "missed" are all in hosts the tool runs whole, which `score.py` counts as missed though CI runs them. Totals only ([per PR](results/2026-12-14-holdout-i-5e5ab53-relabel.tsv)) | 395/602/1641 | 19% | 40% | 73/37/110 | 33 s | mean 17%, median 1% (11%) |
| 2026-12-14 | Tool (4f2bb97): an attribute created with `new` runs from the code that creates it (Api's `ExceptionHandlerFilterAttribute`, which a model convention adds to every controller, was `ignored` as dead code: #8684 now runs Api whole, 1% to 80%, though its change there is IL-identical); a registrations-only helper in another project counts as its registrations (#8812: 5 hosts' startup to 1; Admin binds the library as metadata, so its call isn't read). Expected routes unchanged ([per PR](results/2026-12-14-tuning500-4f2bb97.tsv), `JOBS=4`) | 8932/198/14584 | 38% | 98% | 559/152/1123 | 35 s | mean 17%, median 1% (8%) |
| 2026-12-14 | Same, holdout i, totals only: unchanged ([per PR](results/2026-12-14-holdout-i-4f2bb97.tsv), `JOBS=4`) | 395/602/1641 | 19% | 40% | 73/37/110 | 27 s | mean 17%, median 1% (11%) |
| 2026-12-14 | **Scoring change** (`score.py`, the user's decision): a host either side runs whole covers its routes. An expected route in a host the tool runs whole counts as found, and a tool route in a host the expected file runs whole (its startup entry) isn't false: CI runs them either way. Before, a label that listed a host's startup and also wrote out its routes counted each one the tool didn't name as missed (#9009: 595). Same outputs as above, rescored; silent misses unchanged (they already excluded those routes). The 2 missed left are #7864's Razor routes ([per PR](results/2026-12-14-tuning500-4f2bb97-hostwide.tsv)) | 9128/2/11791 | 44% | 100% | 559/152/1123 | 35 s | mean 17%, median 1% (8%) |
| 2026-12-14 | Same scoring, holdout i, totals only ([per PR](results/2026-12-14-holdout-i-4f2bb97-hostwide.tsv)) | 997/0/854 | 54% | 100% | 73/37/110 | 27 s | mean 17%, median 1% (11%) |

**Suite run** (since 2026-12-10) is what the tool is for: the share of the server's 738 controller routes
(`routes.txt`, from `trace-route --all-routes` at 2e8822023f; 743 at the oldest PR's commit) that CI would run for a
PR. That's the listed routes, plus every route of a host in `hosts`, or everything when the PR widens. In brackets is
the share the labels select. Route precision hid the real cost: on the 170 tuning PRs, the false routes outside
whole hosts add up to under 1% of the suite, while whole-host selections made up 38 of the old 39%:
- registration code: 18 points
- callbacks or constructors whose path ran through a registration: 7
- SQL: 5
- `Startup`/`Program` changes: 4
- widening PRs: 3
- project, package, settings and view files: 2

The DI-registration rule (2026-12-10, second, `LABELLING.md`) says a changed registration reaches what calls the
registered service, not the startup of every host. Relabelling changed 41 of the 65 labels that had a startup entry.
The tool followed (8e39c7e):
- Tuning: median suite run 13% to 1%, mean 39% to 26%; PRs running half the suite or more, 66 to 41.
- Holdout: median 80% to 14%, mean 56% to 34%.
- Route recall held at 96% and 88%, but the holdout's silent misses rose from 0 to 10. Its 57 missed routes are the
  same ones as before; 10 of them had been covered only because their whole host was selected. Nobody has read which.
- The first cut sent `UserService`'s framework overrides to `IUserService`'s callers (#8915: 59 Api routes to 342).
  Implementations that extend a framework type now keep their registration.
- What's left on tuning: framework callbacks and overrides (7 points; Identity token providers, Swagger filters,
  `UserService`'s `UserManager` overrides), SQL (5), registration code the rule keeps host-wide (5: options, auth
  handlers, framework services), `Startup` changes (4), widening (3), files (2).
- Draw 13 and holdout c-d (50 PRs, 2026-12-10, `prs.tsv` comments) bring the benchmark to 250 PRs: 200 tuning, 50
  holdout. On their first blind score, recall is 100% on both (3 tuning misses, 1 of them silent: #7743's
  `get-authenticator`, reached through a token's serialized `Valid`), but the suite run is 22-25% against labels of
  1-5%. Draw 13's whole-host selections come from a `.resx` file, project and package files, Swagger filters, a cache
  service and a feature-flag constant reaching all of Api, and 2 widening PRs.
- The serializer rule (fae0032) fixed #7743's silent miss (`get-authenticator` reads the removed `Valid` override only by
  serializing the token) and changed two other tuning PRs by 2 and 6 false routes. Its first cut matched every type
  through a `Dictionary<string, object>` (median suite run 1% to 80%). Its second still followed `data.ToToken()` to every
  token's `Protect`, and Duo's ends at a framework token provider: #7743 and #7500 selected 6 whole hosts. Constructing a
  generic caller for the walked type fixed that.
- The holdout a-d was spent on 2026-12-10 (`# draw spent holdout` in `prs.tsv`) to read its 10 silent misses: all
  were #9023's, routes its label listed only because `RegisterUserCommand`'s constructor gained a dependency, which the
  constructor rule's relabelling had missed. Its other 47 missed routes and 20 entries were all inside whole-host
  selections (a shared Admin `_Layout.cshtml`, SeederUtility's commands under its `Program.Main`, middleware under its
  host's startup), so CI ran them. A new holdout e-f (50 PRs, seeds 20261216-7) was drawn and labelled blind; its
  first score has recall 97% with 5 silent misses, and the suite run is 28% (median 2%) against labels of 5%.
- The feature-flag-key rule (2026-12-10, `LABELLING.md`): new holdout labellers listed `GET /config` for a changed
  `FeatureFlagKeys` constant, since `IFeatureService.GetAll` serves every known flag there; 13 tuning labels and one
  holdout label gained it. The tool doesn't follow that yet: 10 of the tuning set's 11 silent misses are `GET /config`
  (the other is #8873).
- `score.py` compares templates without a trailing slash: ASP.NET ignores it, and #8485's label kept
  `[HttpPost("access/")]`'s.

The constructor rule (2026-12-10, see `LABELLING.md`): a constructor change that only adds, removes or swaps injected
dependencies reaches nothing; a broken registration is for DI validation (`ValidateOnBuild`) to catch. Six relabellers
removed 813 items from 48 labels, which accounts for most of the first blind score's misses: draw 11's recall goes from
86% to 91%, draw 12's from 84% to 96%, and silent misses from 71 to 1 (#8873). The tool then dropped the same changes:
634 fewer false routes on the tuning set and 50 on the holdout, with every PR finding and missing exactly what it did.

The first three 2026-12-10 rows are the same tool (source at 5234738) on PRs it was never tuned on, scored once before anyone
read a failure. The first 100 score exactly as before. On the new ones:
- Recall falls from 97% to 84-89%. Draw 11 has 5 silent misses (2 PRs), draw 12 has 66 (4 PRs: #7444, #7602, #7629,
  #8000); the holdout has none. CI widens on 3 of 35, 2 of 35 and 3 of 30 PRs.
- The older PRs (draw 12) miss more but aren't worse overall: 84% recall against draw 11's 86%.
- The labellers split on constructors: some list every action of a controller that injects a changed service (`# via
  ctor`), others only routes that call one of its members. Precision depends on which reading a PR got.
- 13 of the older PRs first crashed (exit 134): they pin SDK 8.0.100, which this machine lacks. `run.sh` now lets the
  installed SDK load them, and those 13 were rerun.

The 2026-12-09 row (fewer widenings) cut the PRs CI widens on from 32 to 0, with the same routes found and missed. Times are from a serial
run; the accuracy is from `JOBS=4` runs (9 minutes instead of 23). A PR widened when any change was `untraced`:
- Dead types: a request, response or requirement nothing names is ignored unless reflection could find it (a runtime
  attribute, a framework base with members to call). A type found by scanning (`typeof(IScene<>)`) comes from the
  scanning code, so SeederApi scenes reach SeederApi (#8323, #8775) instead of widening.
- Files that are neither C# nor SQL: documentation, tooling, test folders, solution files and `.mjml` sources are
  ignored; a `.hbs` mail template reaches the code naming it; any other file in a project reaches the executables
  including it (their startup, so their suite). Razor-only members reach the hosts rendering the views.
- Static constructors, static-field origins, and the mention fallback for types with no known origin.
- `[NonAction]` helpers aren't framework-called, a controller type runs for its actions (#8647), and an interface
  added to a declaration walks its properties, not their accessors (#8437).
The extra entries (224 to 296) are those executables' startups: a host-wide run of one suite instead of all of them.

The two CI-mode rows before it are the iteration on all ten draws (`score.py`'s "all" line):
- Silent misses (missed routes on a PR CI doesn't widen, in a host no entry covers) went from 20 to 0. The 49 remaining
  misses are on six PRs, all behind framework code (ASP.NET Identity's `UserManager`, token providers) whose host is
  reached host-wide.
- The median PR went from 15 s to 12 s, mostly by not running source generators. CI widens on 32 of 100 PRs (was 34).
- Most of the false routes that are left come from a handful of PRs: #8108's `User.UserKeyId` (232, a property no code
  reads, so every place a `User` comes from counts), #9020's `User_Update` (81, routes the brief counts but its label
  leaves out), and constructor changes in draws 1-4, whose labels leave constructor-only paths out.
- #8599 crashed in this run (`WithNullableAnnotation` on a type that doesn't support it). After the fix it was rerun on
  its own: same output as before.

On the first ten PRs alone, the 10 remaining misses are all #8994, which needs attribute usages followed. Of the entry-point differences, the
extra minimal-API mappers are correct flags. The rest is naming granularity:
- `ExecuteAsync` vs `StartAsync`
- a job's first member reached vs `ExecuteJobAsync`
- the mapper vs `Startup.Configure`

The only kind missing outright is CLI commands.

On the second draw alone: 121/22/2, 98% precision, 85% recall, entries 27/0/4, slowest 39 s.
- All 22 misses (#8898's 15, #8956's 7), since fixed, were actions that call another action, mostly `[Obsolete]` POST aliases of PUT
  and DELETE actions. TraceRoute stopped at the first action it reached and never asked who called it.
- The 2 false routes and the extra job are #9021's keyed policy-handler dispatch (see Caveats).
- The 3 extra entries are #8428's grant-validator constructors. A changed constructor on an entry type is reported as
  an entry point, even though it only stores a new dependency.

With the walk continuing past actions, the remaining misses are #8994's 10 and the false routes are #9021's 2. The
first attempt also turned `RedirectToAction(nameof(Index))` into a call (6 false routes on #8851/#8852), so names
inside `nameof` are now skipped.

On the third draw alone: 82/0/2, 98% precision, 100% recall, entries 11/1/0. Seven of ten PRs matched exactly.
- The 2 false routes are #8946: dropping a parameter from a controller's primary constructor counts as a change to the
  controller's declaration, so it reaches every action on it.
- The missed entry is #8781's `SsoAuthenticationMiddleware.Invoke`. TraceRoute has no middleware kind; the trace
  stops there under Unknown.

On the fourth draw alone: 183/0/29, 86% precision, 100% recall, entries 34/3/5. Eight of ten PRs matched every route,
including #9008 (all three mail providers, 113 routes).
- The 29 false routes and 3 false IdentityServer entries are #9022: a base-class method calls an abstract member on
  `this`, and the walk keeps every caller of the base method whatever subtype it's called on.
- Two entries are named after a helper on an entry type instead of the member the framework calls (#8808's
  `AddJobsServices`, #9008's `ProcessAssignmentAsync`).
- #9008's third missed entry is `SsoAuthenticationMiddleware.Invoke` again.
- The fourth draw ran against a worktree at a newer `origin/main` (2e8822023f), because two of its PRs postdate the
  earlier one.

Scored from the JSON for the first time (2026-12-09), the totals are unchanged: 773/0/33, entries 99/11/31. CI would
have widened on all 40 PRs. Every run listed two load failures, `Sql.sqlproj` and `AppHost` (Aspire's ASPIRE010).
Both are fixed: only `.csproj` projects are loaded, and Aspire app hosts are left out like test projects. Without the load failures, 7 PRs are clean (8877, 8898,
8951, 8968, 8994, 9024, 9112). The other 33 have, in items across all PRs:
- 172 "stops at callers that nothing calls" (27 PRs)
- 87 "no callers in code", 28 of them constructors (13 and 18 PRs)
- 37 non-C# files (11 PRs)
- 12 type declarations not traced (8 PRs)
- 9 files outside the loaded solution (3 PRs)

## SDK results (sdk-internal)

`benchmark/sdk` holds 35 tuning PRs and `benchmark/sdk/holdout` 15, drawn from sdk-internal's 2026 history (no bots,
no PRs that only touch CI or docs). They were labelled blind from `sdk/LABELLING.md`. "Routes" here are exports
(`Type.method  [wasm|uniffi]`). Run them with `JOBS=3 benchmark/run.sh <sdk-repo> <out> benchmark/sdk`.
Times are warm: a cold base commit takes 50-150 s to index, then about 1 s.

| Date | Change | Exports ok/missed/false | Precision | Recall | Silent misses | Slowest PR |
|---|---|---|---|---|---|---|
| 2026-12-10 | First blind score, tuning (source at d6524e1) ([per PR](results/2026-12-10-sdk-tuning-d6524e1.tsv)) | 977/21/5116 | 16% | 98% | 4 | 91 s (cold) |
| 2026-12-10 | Cargo: only modified dependencies, item-defining macro calls (b1b50a7), tuning | 977/21/3412 | 22% | 98% | 10 | 2 s |
| 2026-12-10 | Dispatch through dyn, generic code with one impl, and blanket adapters, without the self type; methods of `#[wasm_export]` impls; added `dyn` impls ([per PR](results/2026-12-10-sdk-tuning-00a8a63.tsv)) | 989/9/2337 | 30% | 99% | 7 | 2 s |
| 2026-12-10 | Same, **holdout**, totals only ([per PR](results/2026-12-10-sdk-holdout-00a8a63.tsv)) | 746/13/540 | 58% | 98% | 1 | 2 s |
| 2026-12-10 | Exports on both bindings, UniFFI's non-`pub` methods, lock file: only replaced packages; label fix #1194 ([per PR](results/2026-12-10-sdk-tuning-6e1a4af.tsv)) | 996/1/2204 | 31% | 100% | 1 | 2 s |
| 2026-12-10 | Same, **holdout**, totals only ([per PR](results/2026-12-10-sdk-holdout-6e1a4af.tsv)) | 755/4/568 | 57% | 99% | 1 | 2 s |
| 2026-12-10 | Refactor: each rule of the SDK trace a methodology class, exports record `needs`/`uses` (9ed7fc7); JSON identical apart from those; 17.45 s against 17.0 for the 35 PRs, warm ([per PR](results/2026-12-10-sdk-tuning-9ed7fc7.tsv)) | 996/1/2204 | 31% | 100% | 1 | 1 s |
| 2026-12-10 | Same, **holdout**, totals only ([per PR](results/2026-12-10-sdk-holdout-9ed7fc7.tsv)) | 755/4/568 | 57% | 99% | 1 | 1 s |

The silent-miss count went up from 4 to 10 at b1b50a7 because 3 PRs (#1194, #1204, #1614) stopped widening. Each had
an item-level macro call that was `untraced`, and those are now traced from the items they define or ignored. Their
misses were already there. The holdout's first run (b1b50a7, mixed with a rebuild during
the run) scored 746/13/866; only its totals were read.

The one tuning miss left is #1614's `*  [wasm]`. The labeller judged that a changed global tracing layer
(`FlightRecorderLayer::on_event`, installed by `init_sdk`) runs for every wasm export that logs. The tool reaches
`init_sdk` (where the layer is named) and the exports that call the changed functions. A layer is a global hook that no
call graph shows, so this needs a rule for `tracing_subscriber::Layer` impls if it matters.

