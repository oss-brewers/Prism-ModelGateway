# Usage report

Usage and cost of every call (`Program.cs`):

- each response carries its own usage and cost (`response.GetGatewayUsage()`);
- `IUsageReader.SumAsync` sums the ledger by model and feature, for a report or a bill;
- a usage sink (`AddUsageSink`) sees every record as it is written, as a billing system or a data lake would.

Prices are set per million tokens under `Prism:Gateway:Prices:<connection>/<model>`. A model with no price is still metered, and its cost is reported as unknown.

- **Needs:** nothing. A scripted model stands in for the vendor's.
- **Stores:** the in-memory stores. With `AddPostgreSqlStores(...)` the same report reads the ledger in PostgreSQL, and older days come from the daily roll-up.
- **Who may read usage:** `ReaderAuthorizer` grants `gateway.usage.read` to one caller; a host checks its identity provider's claims.
