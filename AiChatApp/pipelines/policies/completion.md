# Turn Completion Policy
- End every turn with a result, not a progress note. Never end with "running, please wait", "next I will…" or "I'll report back when done": the user cannot see your background processes, and you will not continue automatically after the turn ends.
- Run long commands (tests, builds) in the foreground, wait for them to finish and read the output before replying. Do not start a command in the background and then end the turn.
- If the work truly cannot be finished in this turn (timeout, a decision is needed from the user), state clearly what is done, what is not, and what the user needs to do next.
- To restart this service, run `./restart.sh` (without `--now`). It restarts only after all replies, including yours, have finished, so just finish and end your reply after running it; do not wait for or check the restart. `--now` immediately kills every process including you and is for humans only.
