# Wait for a job

`jobs wait` waits for a durable job to finish and reports its status.

```powershell
motif jobs wait <jobId> --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

Exit codes tell how the job ended, so a script need not read the status: `0` completed, `3` the wait ended without a settled result, either because the job is still running (resume the wait) or because it finished but its cleanup could not be confirmed (inspect the job), `5` the whole-run time limit stopped parsing, `8` the job failed, was interrupted or finished with an Assessment failure, `9` the job was cancelled. The status is printed on stdout for `0`, `8` and `9`.

Without `--wait-timeout-ms` the wait ends after 30 minutes and the job goes on. Use `--wait-timeout-ms` to limit how long to wait. If parsing stops at the whole run's time limit, the command exits with code 5 and reports the number of words done and not done. Use [Inspect a job](cmd:jobs%20show) to read its status later.

For a Dry Run or Trial, add `--wait-terminal` to cancel that job at the wait limit or on Ctrl+C. `--wait-terminal` needs `--wait-timeout-ms`, so the limit that cancels the job is one you chose. Motif allows up to eight more seconds to record cancellation and confirm cleanup. The refusal includes `jobId`, the last observed `status`, whether that status was `terminal`, and whether `cleanup` was `complete` or `incomplete`. Inspect the job before starting replacement work if cleanup could not be confirmed.
