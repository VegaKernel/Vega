# Economy provider and consumer example

Build both projects with .NET 11:

```sh
dotnet build samples/Vega.EconomyProviderSample -c Release
dotnet build samples/Vega.PluginSamples -c Release
```

Install only the two sample DLLs in ServerPlugins on a disposable Vega server and enable both modules. Grant an authenticated test player `vega.samples.wallet`, then run:

```text
/samplewallet Vega.Samples.EconomyProvider demo gold
```

Expected: total 125, reserved 25, available 100. The provider grants Read only to Vega.Samples.Usability; all writes and other consumers are denied. Stop the provider and repeat to see Unavailable. Restart it to resolve the new activation.

The numbers are fixed fixtures, not currency. This is deliberately not a persistent ledger and must not be used as a production economy. See [service and economy contracts](../../docs/plugin-services-data.md) for transactional provider obligations and retry semantics.
