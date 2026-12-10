using TraceRoute.Sdk;

namespace TraceRoute.Tests;

public class CargoTests
{
    const string Vault = """
        #[bitwarden_ffi::wasm_export]
        impl FoldersClient {
            pub fn create(&self) { zxcvbn::check() }
        }
        """;

    static readonly Dictionary<string, string> Manifests = new()
    {
        ["Cargo.toml"] = "[workspace]\nmembers = [\"crates/*\"]\n[workspace.dependencies]\nzxcvbn = \"3.0\"\n",
        ["crates/bitwarden-wasm-internal/Cargo.toml"] = "[package]\nname = \"bitwarden-wasm-internal\"\n[dependencies]\nbitwarden-vault = { workspace = true }\n",
        ["crates/bitwarden-vault/Cargo.toml"] = "[package]\nname = \"bitwarden-vault\"\nversion = \"1.0.0\"\n[dependencies]\nzxcvbn = { workspace = true }\n[dev-dependencies]\nwiremock = \"1\"\n",
        ["crates/bw/Cargo.toml"] = "[package]\nname = \"bw\"\n[dependencies]\nbitwarden-vault = { workspace = true }\n",
    };

    static SdkReport Trace(string path, string old, string @new)
    {
        var index = new ScipBuilder().Define("crates/bitwarden-vault/src/lib.rs", Vault, "create", "bitwarden-vault impl#[FoldersClient]create().").Build();
        var workspace = new RustWorkspace(index, new Dictionary<string, string>(Manifests) { ["crates/bitwarden-vault/src/lib.rs"] = Vault });
        var tracer = new SdkTracer(workspace);
        Cargo.Trace(path, old, @new, Manifests, workspace, tracer);
        return tracer.Report();
    }

    [Fact]
    public void ModifiedDependency_ReachesItsCratesExports_AddedOrDevOrMetadataReachNothing()
    {
        var vault = Manifests["crates/bitwarden-vault/Cargo.toml"];

        Assert.Equal("FoldersClient.create  [wasm]", Assert.Single(Trace("crates/bitwarden-vault/Cargo.toml", vault, vault.Replace("{ workspace = true }", "{ workspace = true, features = [\"ser\"] }")).Hits).Export.ToString());
        Assert.Single(Trace("Cargo.toml", Manifests["Cargo.toml"], Manifests["Cargo.toml"].Replace("3.0", "3.1")).Hits);
        Assert.Empty(Trace("crates/bitwarden-vault/Cargo.toml", vault, vault.Replace("[dev-dependencies]", "serde = \"1\"\n[dev-dependencies]")).Hits);
        Assert.Empty(Trace("crates/bitwarden-vault/Cargo.toml", vault, vault.Replace("wiremock = \"1\"", "wiremock = \"2\"").Replace("1.0.0", "1.1.0")).Hits);
    }

    [Fact]
    public void LockFile_AVersionChangeReachesTheWorkspaceCratesAboveIt_ANewPackageDoesNot()
    {
        const string Lock = """
            [[package]]
            name = "bitwarden-vault"
            version = "1.0.0"
            dependencies = [
             "zxcvbn",
            ]

            [[package]]
            name = "zxcvbn"
            version = "3.0.1"
            source = "registry+https://github.com/rust-lang/crates.io-index"
            dependencies = [
             "fancy-regex",
            ]

            [[package]]
            name = "fancy-regex"
            version = "0.11.0"
            source = "registry+https://github.com/rust-lang/crates.io-index"
            """;

        Assert.Single(Trace("Cargo.lock", Lock, Lock.Replace("0.11.0", "0.12.0")).Hits);
        Assert.Empty(Trace("Cargo.lock", Lock, Lock + "\n[[package]]\nname = \"criterion\"\nversion = \"0.8.0\"\nsource = \"registry\"\n").Hits);
    }

    [Fact]
    public void Shipped_IsTheBindingCratesAndWhatTheyDependOn()
    {
        Assert.Equal(["crates/bitwarden-vault", "crates/bitwarden-wasm-internal"], Cargo.Shipped(Manifests).Order());
    }
}
