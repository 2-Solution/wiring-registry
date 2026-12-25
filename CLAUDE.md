# Working on wiring-registry

## Git worktrees (operator decision 25.12.2026, https://github.com/2-Solution/aipc/issues/396; the same rule applies to every project)

- Every agent and every session works in its own plain git worktree, one per branch, in one place:
  `<parent of the repo>/worktrees/<repo>/<name>`, on the workstation `~/github/worktrees/wiring-registry/<name>`.
  Create it with `git -C ~/github/wiring-registry worktree add ~/github/worktrees/wiring-registry/<name> -b <branch> origin/main`
  (`<name>` = the branch without its prefix, `/` replaced by `-`).
- Plain `git worktree add` only: not Claude Code's built-in worktree isolation (`isolation: "worktree"`, folders
  under `.claude/worktrees/`), and no second clone of the repo. Sub-agents get a worktree made the same way.
- Never work in the main checkout (`~/github/wiring-registry`): every change on a branch in its own worktree, merged through a
  pull request.
- An agent removes its own worktree and branch when it finishes (after the merge, `git worktree remove` +
  `git branch -d`, remote branch deleted with it).
- Every session checks at its start which worktrees are left (`git worktree list`) and removes the ones no longer
  in use (branch merged or its PR merged/closed, no unpushed commits, no uncommitted changes).
