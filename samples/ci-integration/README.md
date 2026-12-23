# Integration tests without secrets

From this directory, with Node.js 24 or later:

```sh
npm ci && npm run test:ci
```

The locked Dev Proxy CLI runs `npm test` against a committed HTTPS mock at a reserved `.invalid` hostname. No account or upstream API is needed. The test checks the profile returned by the mock, and Dev Proxy saves a JSON report in `.devproxy/reports/`.

On a trusted runner, set `INTEGRATION_MODE=live`, an HTTPS `INTEGRATION_API_URL` and `INTEGRATION_API_TOKEN`, then run `npm ci` and `npm test` without Dev Proxy. The sample expects `/v1/profile` to return test user `ci-fixture` with the `reader` role. Supply a staging service with that fixture or adapt the assertion to your test account. Never expose the token to the fork job.

See the [GitHub Actions, Azure Pipelines and GitLab CI recipes](../../skills/dev-proxy/references/ci-cd-integration.md). The [repository test workflow](../../.github/workflows/one-step-ci-tests.yml) also runs Python and .NET clients and checks that a deliberate early retry receives a failing proxy verdict.
