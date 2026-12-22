"""Runs a command and saves the /proc io counters of everything it started.

Usage: motif-count-writes.py OUT COMMAND [ARG...]

Linux adds a process's counters to whoever reaps it, so this process adopts what outlives the command (a child
subreaper) and waits for it. What is still running after MOTIF_WRITE_COUNT_WAIT_SECONDS (10) is left running and
named in OUT.uncounted; that file also stands while the command runs, so a step stopped early shows as uncounted.
"""
import ctypes
import os
import signal
import subprocess
import sys
import time

PR_SET_CHILD_SUBREAPER = 36


def children():
    for name in os.listdir("/proc"):
        if not name.isdigit():
            continue
        try:
            with open(f"/proc/{name}/stat", "rb") as stat:
                fields = stat.read().rsplit(b")", 1)[1].split()
            if int(fields[1]) != os.getpid():
                continue
            with open(f"/proc/{name}/cmdline", "rb") as cmdline:
                command = cmdline.read().replace(b"\0", b" ").decode("utf-8", "replace").strip()
        except OSError:
            continue
        yield f"pid {name} {command[:160]}".rstrip()


def reap():
    """Reaps every child that has ended; False when none is left."""
    try:
        while os.waitpid(-1, os.WNOHANG)[0]:
            pass
    except ChildProcessError:
        return False
    return True


def main(out, command):
    marker = out + ".uncounted"
    with open(marker, "w") as file:
        file.write("stopped before its writes were counted\n")
    missed = []
    if ctypes.CDLL(None).prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0) != 0:
        missed.append("processes that outlive their parent: this kernel refused a child subreaper")
    # A handler, unlike SIG_IGN, is reset in the command, which gets the interrupt itself.
    signal.signal(signal.SIGINT, lambda *_: None)
    child = subprocess.Popen(command, close_fds=False)
    while True:
        pid, status = os.waitpid(-1, 0)
        if pid == child.pid:
            break
    deadline = time.monotonic() + float(os.environ.get("MOTIF_WRITE_COUNT_WAIT_SECONDS") or 10)
    running = reap()
    while running and time.monotonic() < deadline:
        time.sleep(0.05)
        running = reap()
    if running:
        missed.extend(children())
        reap()
    with open("/proc/self/io") as io, open(out, "w") as file:
        file.write(io.read())
    if missed:
        with open(marker, "w") as file:
            file.write("".join(line + "\n" for line in missed))
    else:
        os.remove(marker)
    code = os.waitstatus_to_exitcode(status)
    return code if code >= 0 else 128 - code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1], sys.argv[2:]))
