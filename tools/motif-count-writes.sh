#!/bin/sh
# Runs a command, then saves this shell's /proc io counters, which include every process it waited for.
out=$1
shift
"$@"
code=$?
cat "/proc/$$/io" >"$out"
exit $code
