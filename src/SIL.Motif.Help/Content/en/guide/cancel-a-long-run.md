# Cancelling a run

While a command is parsing or waiting for a job, press Ctrl+C in its terminal to cancel it. Press Ctrl+C a second time to stop the parser processes and exit at once.

A job that is queued or running in the background is cancelled by its id. [`jobs list`](cmd:jobs%20list) shows the jobs, and [`jobs cancel`](cmd:jobs%20cancel) requests the cancellation:

```powershell
motif jobs cancel <jobId> --project <fwdata>
```

Cancelling does not erase completed Assessments, change a Proposal or change the FieldWorks project.
