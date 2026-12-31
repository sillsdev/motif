# 0050. Each cost has one limit that warns and only goes down

**Status:** Accepted, 2026-12-22 (owner asked for it, #2108). D4 amended by [ADR 0053](0053-work-follows-the-size-of-the-change.md) D4: a test that counts work does fail.

## Context

Builds, tests and commands grew expensive one small step at a time, and nothing said so. Only the disk writes of a CI test run had a limit. Without limits, what #2084 removes comes back the same way. The owner also does not want to be stopped while getting work done.

## Decisions

### D1. Delete before optimizing

A new saved file, copy, table, project or export names who reads it. With no reader, it is not added.

### D2. Every cost has one limit, in `tools/cost-limits.json`

The report and the builds read the numbers from that file alone; this record lists the first ones, which are what main measured when they were set.

### D3. A limit only goes down

The pull request that saves something lowers the limit with it. Raising one needs the owner's yes, linked in the pull request. No CI check can prove that yes: a check sees only the new number. Reviewers check the link.

### D4. A limit warns and never fails

No cost turns a build, a pull request or the merge queue red, locally or in CI, also when a figure is missing or the report itself crashes. Tests of behaviour are unchanged. A warning is seen in three places:

- A local build prints one line naming the source counts over their limit, and nothing when none is.
- A CI run has a job that no required check needs. It writes one short summary, and warns only about what is over its limit and worse than before: the source counts against the commit the change starts from, the rest against the last merge-queue runs. With nothing to compare with, it says "no earlier figures" and does not warn. A figure it could not take is named.
- A nightly job keeps one issue, "Cost limits: what is over", with every cost over its limit and the largest growth since last week. It closes the issue when nothing is over, and does nothing when it cannot list the issues.

### D5. Time is judged against a goal per kind of test

A test that opens a project has a goal of 5 s, any other 1 s. A test opens a project when its class's source names one. Runners differ: the same tests took from 6,999 s to 10,878 s of summed time in 40 merge-queue runs. So the nightly job takes each test's middle time over seven runs. A pull request has one run, scaled to the speed of the earlier ones; it names a new test over its goal, and an old one only when it is over its goal, twice as slow as in any earlier run and more than 10 s slower.

## The limits

| Cost | First limit | Measured from |
|---|---|---|
| Disk writes of a CI test run | 10,000,000 bytes | what the shards record |
| Project loads, grammar exports and bytes left changed by capture, the first query, a Trial and an Apply on the small sample project | the `commands` entries | lines two tests print |
| Project files; test projects | 58; 25 | the source |
| Packaging steps an ordinary pull request runs | none | the workflows |
| One build output (Linux CI) | 870,000,000 bytes | the build job |
| Libraries in that output that are copies of another | 562,000,000 bytes | the build job |
| All test time of a CI run | 12,500 s | the shards' results |
| Tests over their goal: without a project; with one | 105; 260 | the shards' results, nightly |

`tools/Report-Costs.ps1` reports all of them; its regression test has its own folder and limits. Stored bytes per word get their limit with #2095.

The bytes a command leaves changed are the sizes of the new or changed files in its project folder and, for a Trial, the Trial's copy. Files written and deleted again are not in it; the disk-write limit of a CI run covers those.

## Consequences

- Growth can merge. The nightly issue is where it is picked up.
- The report adds no test suite and no build, and takes under one runner-minute.
- A slice of #2084 is not finished until its limit is lowered.
