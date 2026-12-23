# Writing a store adapter

Requirements: `GW-STO-*`, `GW-TEN-4`, `GW-TEN-5`. Design 05 and design 06 §3.

A store adapter keeps the gateway's usage, quotas and settings in a database other than PostgreSQL. It references `PrismAI.Gateway.Abstractions`, and is proved by the conformance suites.

## The interfaces

| Interface | Holds | Required |
|---|---|---|
| `IUsageLedger` | Usage records: `AppendAsync`, `QueryAsync`, `SumAsync`, `RemoveTagsAsync`, `PurgeAsync`, `DeleteTenantAsync`, `ExportTenantAsync` | yes |
| `IQuotaStore` | Limits, counters and warning marks: `GetLimitsAsync`, `SetLimitsAsync`, `GetUsageAsync`, `MarkWarnedAsync` | yes |
| `ITenantSettingsStore` | Versioned settings: `GetAsync`, `UpdateAsync`, `ListVersionsAsync`, `DeleteAsync` | yes |
| `ITenantSettingsChanges` | Notice of a change made by another instance | for several instances |
| `IGatewayManagementReader` | Sums across tenants, given a `GatewayManagementScope` | for cross-tenant reads |
| `ITenantDirectory` | The tenants that have data, for purges | for purges |
| `IStoreHealthProbe` | The store's health | for health checks |

## Rules

Every adapter must keep these rules:

1. **The tenant is the first argument of every operation, and the only tenant the operation touches.** An append that names another tenant in a record is refused, and nothing is written.
2. **Another tenant's identifier answers like one that does not exist:** an empty page, a count of 0, null. Never "forbidden".
3. **An append is idempotent by record id.** A record appended twice is counted once.
4. **An append and its counters are one transaction.** The four quota counters (tokens and cost, day and month) move only with the rows that were inserted. A failed append changes neither records nor counters.
5. **Settings versions rise by one,** and a write that names a stale version is refused (`settings.version_conflict`).
6. **`MarkWarnedAsync` succeeds once** per tenant, kind and period, under concurrency.
7. **Keyset pages are stable** while records arrive.
8. **Sums leave unknown costs out,** and count them.
9. **Every operation honours cancellation,** and stays within the timeouts the gateway gives it.

Where the database allows it, add the layers that PostgreSQL has: a tenant setting for each transaction, row-level policies, and an application role that cannot bypass them or change the schema.

## Registering it

```csharp
public static PrismGatewayBuilder AddMyStores(this PrismGatewayBuilder builder)
{
    builder.Services.Replace(ServiceDescriptor.Singleton<IUsageLedger, MyLedger>());
    builder.Services.Replace(ServiceDescriptor.Singleton<IQuotaStore, MyQuotaStore>());
    builder.Services.Replace(ServiceDescriptor.Singleton<ITenantSettingsStore, MySettingsStore>());
    return builder.UseExternalStores();
}
```

`UseExternalStores()` tells the gateway the in-memory stores were replaced. It cannot be combined with `WithoutStores()`.

## Proving it

Derive test classes from the suites in `PrismAI.Gateway.Conformance`:

```csharp
public sealed class MyStoreConformance : StoreConformance            // TCK-GATEWAY-STORE
{
    protected override ValueTask<StoreSet> CreateStoresAsync() => ...;   // a fresh, empty StoreSet(ledger, quotas, settings, changes)
}

public sealed class MyTenancyConformance : TenancyConformance        // TCK-GATEWAY-TENANCY
{
    protected override ValueTask<StoreSet> CreateStoresAsync() => ...;
}
```

- **`StoreConformance`** checks every rule above.
- **`TenancyConformance`** seeds two tenants with data of the same shape. Acting as the first tenant, it then tries to read and change the second's data, through every member and with real and guessed identifiers, and expects nothing.
- **Your own raw-access tests.** If your database has its own isolation layers, add tests that reach past the interfaces, as `PostgreSqlTenancyConformance` does with raw SQL under the application role.

An adapter for a host's own connections (`IConnectionSource`) is proved by `ConnectionSourceConformance`.
