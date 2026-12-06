# claude-code-account-rotation

Restore, build and test with the commands in [README](README.md#build).

## Code Review Rules

Each line names a rule CI does not enforce; the linked file states it in full.

- Org-wide criteria: [`REVIEW.md`](https://github.com/melodic-software/standards/blob/main/REVIEW.md) in `melodic-software/standards`.
- Posture: no model API calls outside the `claude` binary, credentials moved and never copied,
  honest identification, no automatic subscription or OAuth rotation (opt-in CI Console API key
  auto-rotation only), bounded usage reads:
  [README](README.md#posture).
- On-disk compatibility: a release reads the files the previous release wrote, with no migrator
  or schema bump: [README](README.md#upgrading-a-release).
- A dated CHANGELOG heading publishes a release on merge; changes meant for one release share one
  branch and one pull request, which dates the heading: [README](README.md#releasing).
- PR title and body: [filing PRs and issues](https://github.com/melodic-software/standards/blob/main/standards/process/filing-prs-and-issues.md).
