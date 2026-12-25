# Contributing to MetaEq

Issues and pull requests are welcome.

## Before you start

- Open an issue for strategy behaviour changes or anything that affects live
  risk; describe the symbol, timeframe, broker clock assumptions, and expected
  versus actual behaviour.
- Keep pull requests focused. Do not mix strategy logic changes with unrelated
  refactors.

## Development

- The cBot source is `MetaEq/MetaEq.cs` (C#, .NET 6, cTrader Automate).
- The MT5 port is `MetaEq.mq5`; keep both implementations aligned when changing
  shared strategy rules, and say in the PR if a change applies to only one.
- The reference parameter files live in `Sets/`. Update them only for
  intentional parameter changes.
- Run `dotnet build MetaEq.sln` and any relevant backtests on a demo account
  before submitting. Include the test evidence in the PR description.

## House rules

- **Never commit credentials, broker logins, account numbers, server addresses,
  private paths or personal data.** Use synthetic values in examples and tests.
- Do not commit build output (`bin/`, `obj/`, `.algo`), local config, or logs.
- Keep documentation accurate. If you change a parameter default, update the
  tables in `README.md`.
- By contributing you agree that your contribution is licensed under the MIT
  License in this repository.
