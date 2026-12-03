---
name: Aspire Bot Improver
description: Implements maintainer-approved issues and keeps samples, docs, and tests fresh, one small pull request at a time.
on:
  schedule: daily on weekdays
  workflow_dispatch:
  skip-if-match:
    query: "is:pr is:open label:aspire-bot"
    max: 3
  permissions:
    issues: read
    pull-requests: read
  # Emergency stop: skip while any open issue or pull request has the aspire-bot:stop label.
  steps:
    - name: Check the aspire-bot:stop emergency stop
      id: kill_switch
      continue-on-error: true
      uses: actions/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3 # v9.0.0
      with:
        script: |
          const { data } = await github.rest.issues.listForRepo({ ...context.repo, state: "open", labels: "aspire-bot:stop", per_page: 1 });
          if (data.length) core.setFailed(`Emergency stop: aspire-bot:stop is on #${data[0].number}.`);
if: >-
  needs.pre_activation.outputs.kill_switch_result == 'success' &&
  (vars.ASPIRE_BOT_MODE == 'active' || vars.ASPIRE_BOT_MODE == 'paused')
# The App credentials are secrets of this environment, which only the default branch can use.
environment:
  name: aspire-bot
  deployment: false
permissions:
  contents: read
  issues: read
  pull-requests: read
  actions: read
  copilot-requests: write
engine: copilot
strict: true
timeout-minutes: 60
imports:
  - shared/aspire-bot.md
concurrency:
  # Every workflow that can open a pull request shares one queue, so each run checks the open
  # pull request limit while nothing else is publishing.
  group: aspire-bot-publish
  cancel-in-progress: false
  queue: max
  job-discriminator: ${{ github.run_id }}
network:
  allowed: [defaults, github, dotnet, node, python, go, java]
tools:
  github:
    toolsets: [default, actions]
    # Only maintainer-trusted content (or issues a maintainer labeled aspire-bot:approved) can drive changes.
    min-integrity: approved
    approval-labels: [aspire-bot:approved]
  edit:
  bash: ["*"]
  cache-memory: true
steps:
  - name: Set up .NET
    uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
    with:
      global-json-file: ./build/global.json
  - name: Set up Node.js
    uses: actions/setup-node@949feb2413d6458794dcd2491c4babbbce0c15c1 # v7.1.0
    with:
      node-version: "24"
safe-outputs:
  create-pull-request:
    title-prefix: "[aspire-bot] "
    labels: [aspire-bot]
    draft: false
    max: 1
    if-no-changes: ignore
    protected-files: allowed
    allowed-files:
      - "samples/**"
      - "tests/**"
      - "README.md"
    staged: ${{ vars.ASPIRE_BOT_MODE != 'active' }}
  add-comment:
    target: "*"
    max: 1
    staged: ${{ vars.ASPIRE_BOT_MODE != 'active' }}
---

# Aspire Bot: improver

Make the repository a little better with **one** focused pull request, or do nothing.

Choose the first available item from this list:

1. **Approved issues.** These are open issues labeled both `aspire-bot:ready` and
   `aspire-bot:approved`, not `aspire-bot:hold`, and with no open pull request that links them.
   Implement the issue and reference it with `Fixes #N`.
2. **Sample freshness.** A sample README that has drifted from its code: commands, ports, file
   names, or resource names that no longer match.
3. **Test gaps.** A sample with no coverage in `tests/SamplesIntegrationTests` where an existing
   test pattern can be applied directly.

Rules:

- Read `/tmp/gh-aw/cache-memory/improver.json` and don't retry items attempted in the last
  14 days. Record your choice and outcome before finishing.
- Search for existing open pull requests or issues covering the same item before starting.
- Keep it small: at most about 300 changed lines, all for one sample or one issue.
- Small sample code changes (at most 5 files and 100 changed lines, outside `tests/`, scripts,
  Dockerfiles, and package source files) are medium risk and can merge after an approving review.
  Larger changes and test changes are high risk and need a human. That's fine; explain the change
  clearly in the Risk section. Documentation-only changes are low risk.
- Build the affected sample (and run its tests if they exist) and report the results.
- When you finish an approved issue, comment on it with a link to the pull request.
- If nothing is worth doing, call `noop`.
