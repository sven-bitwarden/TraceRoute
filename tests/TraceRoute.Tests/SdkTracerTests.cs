using TraceRoute.Sdk;

namespace TraceRoute.Tests;

public class SdkTracerTests
{
    const string Api = """
        pub trait FoldersApi {
            /// POST /folders
            fn post(&self, name: &str);
        }
        """;

    const string Vault = """
        pub struct Folder { pub name: String }
        pub struct FoldersClient { api: Box<dyn FoldersApi> }
        impl From<String> for Folder {
            fn from(name: String) -> Self { Folder { name } }
        }
        #[bitwarden_ffi::wasm_export]
        impl FoldersClient {
            pub fn create(&self, name: String) { save(self, name) }
            pub fn rename(&self) -> Folder { "x".to_string().into() }
        }
        fn save(client: &FoldersClient, name: String) { client.api.post(&name) }
        #[cfg(test)]
        mod tests {
            fn t(client: &FoldersClient) { super::save(client, String::new()) }
        }
        """;

    static RustWorkspace Workspace()
    {
        var index = new ScipBuilder()
            .Define("crates/bitwarden-api-api/src/apis/folders_api.rs", Api, "FoldersApi", "api apis/folders_api/FoldersApi#")
            .Define("crates/bitwarden-api-api/src/apis/folders_api.rs", Api, "post", "api apis/folders_api/FoldersApi#post().")
            .Define("crates/vault/src/lib.rs", Vault, "Folder", "vault Folder#")
            .Define("crates/vault/src/lib.rs", Vault, "FoldersClient", "vault FoldersClient#")
            .Define("crates/vault/src/lib.rs", Vault, "from", "vault impl#[Folder][`From<String>`]from().")
            .Define("crates/vault/src/lib.rs", Vault, "create", "vault impl#[FoldersClient]create().")
            .Define("crates/vault/src/lib.rs", Vault, "rename", "vault impl#[FoldersClient]rename().")
            .Define("crates/vault/src/lib.rs", Vault, "save", "vault save().")
            .Define("crates/vault/src/lib.rs", Vault, "t", "vault tests/t().")
            .Reference("crates/vault/src/lib.rs", Vault, "FoldersApi>", "api apis/folders_api/FoldersApi#")
            .Reference("crates/vault/src/lib.rs", Vault, "Folder {", "vault Folder#", 2) // the impl's self type
            .Reference("crates/vault/src/lib.rs", Vault, "Folder {", "vault Folder#", 4) // rename's return type
            .Reference("crates/vault/src/lib.rs", Vault, "save(self", "vault save().")
            .Reference("crates/vault/src/lib.rs", Vault, "save(client, String", "vault save().")
            .Reference("crates/vault/src/lib.rs", Vault, "post(&name", "api apis/folders_api/FoldersApi#post().")
            .Build();
        return new RustWorkspace(index, new Dictionary<string, string>
        {
            ["crates/bitwarden-api-api/src/apis/folders_api.rs"] = Api,
            ["crates/vault/src/lib.rs"] = Vault,
        });
    }

    static List<string> Exports(SdkReport report) => [.. report.Hits.Select(h => h.Export.ToString()).Distinct().Order()];

    [Fact]
    public void Routes_ReachTheExportsThatCallTheirOperation_NotFromTests()
    {
        var workspace = Workspace();
        var operation = Assert.Single(ApiOperations.Find(workspace));
        Assert.Equal(("Api", "POST /folders  [Api]"), (operation.Host, operation.Route));
        Assert.Equal(ApiOperations.Key("Api", "POST", "/Folders/"), ApiOperations.Key(operation.Host, operation.Verb, operation.Template));

        var tracer = new SdkTracer(workspace);
        tracer.Trace(operation.Route, null, [operation.Symbol]);

        var hit = Assert.Single(tracer.Report().Hits);
        Assert.Equal("FoldersClient.create  [wasm]", hit.Export.ToString());
        Assert.Equal(["FoldersClient::create", "save", "FoldersApi::post"], hit.Chain);
    }

    [Fact]
    public void TraitImplMethod_ReachesWhereverItsTypeIsUsed()
    {
        var tracer = new SdkTracer(Workspace());
        tracer.Trace("Folder::from", null, ["rust-analyzer cargo vault 1.0.0 impl#[Folder][`From<String>`]from()."]);

        Assert.Equal(["FoldersClient.rename  [wasm]"], Exports(tracer.Report())); // .into() names no From, but rename returns a Folder
    }

    [Fact]
    public void ChangedItems_AreTracedInTheBase_AndAChangedExportIsItself()
    {
        var workspace = Workspace();
        var head = Vault.Replace("client.api.post(&name)", "client.api.post(name.trim())").Replace("{ save(self, name) }", "{ save(self, name); }");
        var headFile = new RustFile("crates/vault/src/lib.rs", head, null);
        var tracer = new SdkTracer(workspace);

        tracer.TraceChanges(RustDiff.Compare("crates/vault/src/lib.rs", workspace.Files["crates/vault/src/lib.rs"].Items, headFile.Items), headFile);

        Assert.Equal(["FoldersClient.create  [wasm]"], Exports(tracer.Report()));
        Assert.Empty(tracer.Report().Untraced);
    }

    [Fact]
    public void MacroCallOutsideAnyItem_IsTracedFromWhatItDefines()
    {
        const string Settings = """
            register_setting_key!(pub const PIN_KEY: String = "pin");
            #[bitwarden_ffi::wasm_export]
            impl PinClient {
                pub fn set(&self) { store(PIN_KEY) }
            }
            """;
        var index = new ScipBuilder()
            .DefineAt("crates/core/src/pin.rs", Settings, "PIN_KEY:", "core PIN_KEY.")
            .Define("crates/core/src/pin.rs", Settings, "set", "core impl#[PinClient]set().")
            .Reference("crates/core/src/pin.rs", Settings, "PIN_KEY)", "core PIN_KEY.")
            .Build();
        var workspace = new RustWorkspace(index, new Dictionary<string, string> { ["crates/core/src/pin.rs"] = Settings });
        var tracer = new SdkTracer(workspace);

        tracer.TraceChanges(RustDiff.Compare("crates/core/src/pin.rs", workspace.Files["crates/core/src/pin.rs"].Items, RustSource.Parse(Settings.Replace("\"pin\"", "\"pin_v2\""))), null);

        Assert.Equal(["PinClient.set  [wasm]"], Exports(tracer.Report()));
    }
}
