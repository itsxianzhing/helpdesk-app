# PostgreSQL integration tests

These tests require a dedicated PostgreSQL database. They do not use SQLite or
EF Core InMemory. Set `HELPDESK_TEST_CONNECTION_STRING` before running them:

```bash
export HELPDESK_TEST_CONNECTION_STRING='Host=localhost;Port=5432;Database=helpdesk_refresh_tests;Username=...;Password=...'
dotnet test Helpdesk.Api.Tests/Helpdesk.Api.Tests.csproj
```

The database name must not contain `dev`, `development`, `prod`, or
`production`. Existing migrations are applied and the test tables are truncated
between tests. Use a disposable PostgreSQL database or a separately provisioned
local test database; the test fixture never targets the application's normal
configuration automatically.
