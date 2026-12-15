using Kleidouchos.Tests.Conformance;

// A real Vault and a real OpenBao for the whole run, started by the first case that needs them.
[assembly: AssemblyFixture(typeof(Stores))]
