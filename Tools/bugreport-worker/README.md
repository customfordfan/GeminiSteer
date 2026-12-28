# Bug report service (Cloudflare Workers + R2)

Receives bug reports sent from the app, stores the dump in R2 and opens the GitHub issue.
Design: `Plans/Completed/BUG_REPORT_SUBMISSION_PLAN.md`.

Two Workers share one R2 bucket:

| Worker | Config | Does |
|--------|--------|------|
| `agopenweb-bugreports` | `wrangler.toml` | `POST /v1/reports` from the app; daily cron: opens issues that failed earlier, prunes storage; nightly cron: starts the scenario harnesses |
| `agopenweb-dumps` | `wrangler.dumps.toml` | `GET /v1/dumps/…` for maintainers, behind Cloudflare Access |

## Tests

```bash
npm install
npm test                 # node --test: zip checks, GitHub JWT, pruning, the Worker end to end
npx wrangler dev         # local run on :8787 with a local R2 bucket
```

## First-time setup

1. **Log in:** `npx wrangler login`.
2. **Bucket:** `npx wrangler r2 bucket create agopenweb-bugreports`, then the 365-day backstop:
   `npx wrangler r2 bucket lifecycle add agopenweb-bugreports expire-old dumps/ --expire-days 365`.
3. **GitHub App** (organisation settings → Developer settings → GitHub Apps → New):
   - Name `AgOpenWeb Bug Reports`, homepage the repo URL, **Webhook: off**.
   - Repository permissions: **Issues: Read and write** and **Actions: Read and write** (for the
     nightly harnesses; Metadata: read is added automatically).
   - Where it can be installed: only this account. Create it, note the **App ID**, generate a
     **private key** (a `.pem` download), then **Install App** on `AgOpenWeb` only.
   - Create the `auto-report` label on the repo.
4. **Secrets:** `npx wrangler secret put GITHUB_APP_ID`, then
   `npx wrangler secret put GITHUB_APP_KEY < path/to/key.pem` (the PKCS#1 file GitHub
   gives is fine).
5. **Deploy:** `npm run deploy`. Put the dumps Worker's address in `DUMPS_URL` in
   `wrangler.toml` and deploy again.
6. **Access on the dumps Worker** (dashboard → Workers → `agopenweb-dumps` → Settings →
   Domains & Routes → workers.dev → enable Cloudflare Access). Edit the Access application's
   policy to allow the maintainers' emails. Copy the team name (`<team>.cloudflareaccess.com`)
   and the application's **AUD** tag into `ACCESS_TEAM` and `ACCESS_AUD` in
   `wrangler.dumps.toml`, and deploy. Until both are set the dumps Worker refuses everything.
7. **Optional:** a tracking issue for pruning summaries; put its number in `TRACKING_ISSUE`.

## Limits (vars in `wrangler.toml`)

- `MAX_BYTES` 50 MB per dump; `DAILY_CAP` 100 reports a day in all; `PER_IP_DAILY` 10 per
  connection a day; the `RATE_LIMIT` binding allows 2 a minute per connection.
- `BUILD_BRANCHES`: a report's build must be a commit on one of these branches. Empty: no check.
- `PRUNE_AT_BYTES` 9 GB / `PRUNE_TO_BYTES` 8 GB: at 9 GB the cron deletes down to below
  8 GB, dumps of closed issues first, then the rest oldest first; an open issue whose dump
  goes gets a comment saying so.

## Nightly scenario harnesses

GitHub's own schedule started this repo's runs 5–8 hours late every day, so the Worker starts
them: at `NIGHTLY_CRON` (05:07 UTC, 23:07 US Central) it dispatches each workflow in
`NIGHTLY_WORKFLOWS` on `NIGHTLY_REF` with `nightly=true`, and the workflow skips itself when
develop has no commit from the last 25 hours. `NIGHTLY_CRON` must be one of `[triggers] crons`.
The App needs **Actions: Read and write**; after adding it in the App's settings, accept the new
permission on the installation (organisation settings → GitHub Apps → Configure). The Worker's
log (dashboard → Workers → `agopenweb-bugreports` → Logs) shows each start or why it failed.

## Renato's version (fork only)

renatorgr/AgOpenWeb has its own service: the app's *Send Report* always sends there
(`app.bugReport.sendFork`; the official service above takes only builds of the official repository, so the fork's app
never sends to it). `src/fork-reports.js`, config `wrangler.fork.toml`.

- The issue is opened on the fork, as `reports.js` opens it on the official repository.
- The dump is not kept in R2: R2 and Cloudflare Access ask for a payment method even on the
  free plan. It is a file of the month's release (`reports-YYYY-MM`) in the private repository
  `DUMPS_REPO`; the issue has only its link, which opens for the people that repository lets in.
- No title or description is needed, only a way to reply (a GitHub username, or an email in the
  dump's `contact.txt`). Builds of commits on `BUILD_BRANCHES` only.
- With GitHub down: 503, and the app's outbox sends the report again later. The same zip sent
  again is the same report (a hash of its end, kept in the file's label): a dump already up is not
  sent up again, and the issue already made for it, also one GitHub made without answering (found
  by the dump's link in its text), is answered instead of a second one. A dump whose issue was not
  made stays up for the send again. So no cron and no pruning.
- Limits on what is read before anything is kept: the form's `meta` at most 1 MB, and an entry of
  the zip inflated a piece at a time, given up past its limit (the size the zip says is the
  sender's word).
- What is not done (Sourcery on fork #510, Renato's version has one reporter in practice): the
  daily caps are read from the release, not reserved, so reports at the same moment can pass
  them by a few; a caller with several connections can fill `DAILY_CAP` for the day (the app's
  outbox sends again the next day); and the build check reads the build the dump says, so it
  turns away honest reports from builds Renato cannot check out, it proves nothing.

**Setup**, once:

1. Cloudflare (free plan): Workers & Pages, pick the workers.dev subdomain (`renatorgr`, which
   `BugReportRemote.DefaultForkEndpoint` names). Then My Profile, API Tokens, Create Token,
   template **Edit Cloudflare Workers**.
2. GitHub: the private repository `AgOpenWeb-Reports` (with a README, so it has a commit). Issues
   on in the fork's settings.
3. A GitHub App on Renato's account: Webhook off; Repository permissions **Issues: Read and
   write** and **Contents: Read and write**; only this account. Generate its private key, then
   install it on `AgOpenWeb` and `AgOpenWeb-Reports` only.
4. The fork's Actions secrets: `CLOUDFLARE_API_TOKEN`, `CLOUDFLARE_ACCOUNT_ID`,
   `FORK_REPORTS_APP_ID`, `FORK_REPORTS_APP_KEY` (the whole `.pem`).
5. Run the workflow **Fork bug report service** (`.github/workflows/fork-bugreport-deploy.yml`).
   It tests, deploys, gives the Worker the App's ID and key, and checks `/v1/health`. After that it
   deploys again by itself when the service's code changes on implements-extras.

Tests: `test/fork.test.js` (with the rest, `node --test test/*.test.js`).
