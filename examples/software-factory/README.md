# Software factory (example package)

Five roles and an orchestrator that loop over one issue until the change is ready for a pull request. It runs on subscription CLIs through the agent mode providers; no API key.

| Role | Model entry | Provider (default) | Access |
|---|---|---|---|
| Orchestrator | `orchestrator` | `claude-cli` (chat mode) | none; it only calls the roles |
| Software Architect | `architect` | `claude-agent` | read |
| Security Architect | `security_architect` | `agy-agent` | read |
| Software Engineer | `engineer` | `claude-agent` | edit |
| Frontend Engineer | `frontend` | `claude-agent` | edit |
| AppSec Tester | `appsec_tester` | `codex-agent` | read |

To move a role to another provider or model, edit its entry under `models` in `agents.json`. Each has a fallback on a different provider.

## Run it

1. Point `workspace` at the checkout the factory may change. Use a task worktree on a feature branch, never a default branch checkout, and only a repository you trust (see "Agent mode" in [`FORMAT.md`](../../FORMAT.md)):

   ```sh
   ln -s /path/to/your/task-worktree examples/software-factory/workspace
   ```

2. Give it one issue with acceptance criteria:

   ```sh
   dotnet run --project src/StandardAgents.Cli -- run --package examples/software-factory --agent factory \
     --message "Issue: <what to build>. Acceptance criteria: 1. ... 2. ..."
   ```

The orchestrator stops after at most three fix rounds and reports what is left. Only failed tests, unmet requirements, conformance gaps, and High or Medium findings trigger a fix round; Low findings and hardening notes are recorded. A finding must name the trust boundary it crosses. When the architect and the tester disagree, the Security Architect settles it and the simpler design wins unless a requirement says otherwise. A small issue with no security surface skips the Security Architect. The roles do not commit; the report suggests commits. It never pushes, merges, or deploys; a person reviews the diff in `workspace` and opens the pull request.

## Limits

1. The orchestrator is a fixed process, not a manager: it has no authority over the roles and makes no judgments of its own.

2. Roles run one after another, not in parallel.
3. `workspace` is one directory for every role, so `read` roles rely on their CLI's permission mode, not on a separate copy.
4. The AppSec Tester works on local code and local instances only.
