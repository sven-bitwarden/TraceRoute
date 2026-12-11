using System.Text.Json;
using TraceRoute.Output;
using TraceRoute.Sdk;
using TraceRoute.Sdk.Seeds;
using TraceRoute.Sdk.Steps;
using TraceRoute.Tracing;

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

    static void TraceRust(SdkTracer tracer, RustWorkspace workspace, string path, string head) =>
        tracer.TraceRust(new RustChangeContext(path, workspace) { OldItems = workspace.Files[path].Items, Head = new RustFile(path, head, null) });

    static List<string> Exports(SdkReport report) => [.. report.Hits.Select(h => h.Export.ToString()).Distinct().Order()];

    [Fact]
    public void Routes_ReachTheExportsThatCallTheirOperation_NotFromTests()
    {
        var workspace = Workspace();
        var operation = Assert.Single(ApiOperations.Find(workspace));
        Assert.Equal(("Api", "POST /folders  [Api]"), (operation.Host, operation.Route));
        Assert.Equal(ApiOperations.Key("Api", "POST", "/Folders/"), ApiOperations.Key(operation.Host, operation.Verb, operation.Template));

        var tracer = new SdkTracer(workspace);
        tracer.Trace(operation.Route, null, [operation.Symbol], null);

        var hit = Assert.Single(tracer.Report().Hits);
        Assert.Equal("FoldersClient.create  [wasm]", hit.Export.ToString());
        Assert.Equal(["FoldersClient::create", "save", "FoldersApi::post"], hit.Chain);
    }

    /// <summary>The SDK sends some requests by hand: login's <c>POST /connect/token</c> has no generated client.</summary>
    [Fact]
    public void RequestBuiltOnAClientsBasePath_IsAnOperation_OfItsHost()
    {
        const string Path = "crates/auth/src/lib.rs";
        const string Auth = """
            pub struct LoginClient { identity_config: Configuration }
            #[bitwarden_ffi::wasm_export]
            impl LoginClient {
                pub fn login(&self) { send(&self.identity_config) }
            }
            fn send(identity_config: &Configuration) {
                let url = format!("{}/connect/token", identity_config.base_path);
                identity_config.client.post(url).send();
            }
            fn upload(config: &Configurations, id: &str) {
                let url = format!(
                    "{}/sends/{}/file",
                    config.api_config.base_path,
                    id,
                );
                config.api_config.client.put(url);
            }
            fn forward(api_url: &str) { client.post(format!("{api_url}/api/v1/aliases")) }
            #[cfg(test)]
            mod tests {
                fn t(api_config: &Configuration) { api_config.client.get(format!("{}/ciphers", api_config.base_path)); }
            }
            """;
        var index = new ScipBuilder()
            .Define(Path, Auth, "LoginClient", "auth LoginClient#")
            .Define(Path, Auth, "login", "auth impl#[LoginClient]login().")
            .Define(Path, Auth, "send", "auth send().")
            .Define(Path, Auth, "upload", "auth upload().")
            .Define(Path, Auth, "forward", "auth forward().")
            .Define(Path, Auth, "t", "auth tests/t().")
            .Reference(Path, Auth, "send(&self", "auth send().")
            .Build();
        var workspace = new RustWorkspace(index, new Dictionary<string, string> { [Path] = Auth });

        var operations = ApiOperations.Find(workspace);

        Assert.Equal(["POST /connect/token  [Identity]", "PUT /sends/{}/file  [Api]"], operations.Select(o => o.Route).Order());
        Assert.Equal(["PUT /sends/{}/file  [Api]"], ApiOperations.Matching(operations, "Api", "PUT", "/sends/{id:guid}/file").Select(o => o.Route));
        Assert.Equal(["POST /connect/token  [Identity]"], ApiOperations.Matching(operations, "Identity", "*", "*").Select(o => o.Route));
        var tracer = new SdkTracer(workspace);
        var token = operations.Single(o => o.Host == "Identity");
        tracer.Trace(token.Route, null, [token.Symbol], null);
        Assert.Equal(["LoginClient.login  [wasm]"], Exports(tracer.Report()));
    }

    /// <summary>A server host selected whole needs every operation of it; an IdentityServer entry of Identity, the token endpoint.</summary>
    [Fact]
    public void ServerTraceStarts_AreItsRoutes_ItsWholeHosts_AndTheTokenEndpointForIdentityServer()
    {
        var starts = SdkAnalysis.Starts(
            [("Api", "GET", "/ciphers/{id:guid}")],
            [("Api", "startup"), ("Identity", "IdentityServer"), ("Sso", "IdentityServer"), ("Api", "Quartz job")]);

        Assert.Equal([("Api", "GET", "/ciphers/{id:guid}"), ("Api", "*", "*"), ("Identity", "POST", "/connect/token")], starts);
    }

    [Fact]
    public void TraitImplMethod_ReachesWhereverItsTypeIsUsed()
    {
        var tracer = new SdkTracer(Workspace());
        tracer.Trace("Folder::from", null, ["rust-analyzer cargo vault 1.0.0 impl#[Folder][`From<String>`]from()."], null);

        Assert.Equal(["FoldersClient.rename  [wasm]"], Exports(tracer.Report())); // .into() names no From, but rename returns a Folder
    }

    [Fact]
    public void EachExport_RecordsTheMethodologiesThatFoundIt_AndWithoutOneItsExportsGo()
    {
        const string From = "rust-analyzer cargo vault 1.0.0 impl#[Folder][`From<String>`]from().";
        var tracer = new SdkTracer(Workspace());
        tracer.Trace("Folder::from", null, [From], Methodologies.Get<ChangedItemSeed>());

        var hit = Assert.Single(tracer.Report().Hits);
        Assert.Equal("ChangedItem, Reference, SelfType", hit.Needs.ToString()); // from -> Folder (its self type) -> rename (returns one)
        Assert.Equal(hit.Needs, hit.Uses);

        var without = new SdkTracer(Workspace(), Rules.Of([Methodologies.Get<SelfTypeStep>()]));
        without.Trace("Folder::from", null, [From], Methodologies.Get<ChangedItemSeed>());
        Assert.Empty(without.Report().Hits);
    }

    [Fact]
    public void Json_ListsEachExportOnce_NeedingWhatEveryChangeNeeds_UsingWhatAnyUses()
    {
        var (seed, reference, self) = (Methodologies.Get<ChangedItemSeed>(), Methodologies.Get<ReferenceStep>(), Methodologies.Get<SelfTypeStep>());
        var export = new Export("wasm", "FoldersClient.rename");
        var report = new SdkReport(
            [new(export, "b", [], Rules.Of([seed, reference, self]), Rules.Of([seed, reference, self])), new(export, "a", [], Rules.Of([seed, reference]), Rules.Of([seed, reference]))],
            [], [], [], []);
        var output = new StringWriter();

        SdkOutput.WriteJson(report, output);

        var json = Assert.Single(JsonDocument.Parse(output.ToString()).RootElement.GetProperty("exports").EnumerateArray());
        Assert.Equal(["a", "b"], json.GetProperty("changes").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["ChangedItem", "Reference"], json.GetProperty("needs").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["ChangedItem", "Reference", "SelfType"], json.GetProperty("uses").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void WithoutTheChangedItemSeed_AChangedExportIsNeitherItselfNorTraced()
    {
        var workspace = Workspace();
        var tracer = new SdkTracer(workspace, Rules.Of([Methodologies.Get<ChangedItemSeed>()]));

        TraceRust(tracer, workspace, "crates/vault/src/lib.rs", Vault.Replace("{ save(self, name) }", "{ save(self, name); }"));

        Assert.Empty(tracer.Report().Hits);
        Assert.Contains(tracer.Report().Ignored, r => r.Member == "FoldersClient::create" && r.Reason == "in a crate no binding links"); // no seed decided it
    }

    [Theory]
    [InlineData(".github/workflows/build.yml", true)]
    [InlineData("crates/bitwarden-core/tests/client.rs", true)]
    [InlineData("README.md", true)]
    [InlineData("scripts/bump.sh", true)]
    [InlineData(".cargo/config.toml", false)] // configures every build: ToolchainSeed
    [InlineData("rust-toolchain.toml", false)]
    [InlineData("crates/bitwarden-core/Cargo.toml", false)]
    public void Tooling_IsWhatNoBindingShips_TheCargoConfigIsnt(string path, bool tooling) => Assert.Equal(tooling, SdkAnalysis.IsTooling(path));

    [Fact]
    public void RustInABindingCrate_IsTracedLikeAnyOther_ItsOtherFilesPackageTheBinding()
    {
        const string Path = "crates/bitwarden-wasm-internal/src/lib.rs";
        var workspace = new RustWorkspace(new ScipBuilder().Build(), new Dictionary<string, string> { [Path] = "fn a() { }" });
        var tracer = new SdkTracer(workspace);

        TraceRust(tracer, workspace, Path, "fn a() { b() }");
        Assert.Empty(tracer.Report().Hosts);

        Assert.True(tracer.Seed(new RustChangeContext("crates/bitwarden-wasm-internal/package.json", workspace)));
        Assert.Equal(["wasm"], tracer.Report().Hosts);
    }

    [Fact]
    public void ChangedItems_AreTracedInTheBase_AndAChangedExportIsItself()
    {
        var workspace = Workspace();
        var head = Vault.Replace("client.api.post(&name)", "client.api.post(name.trim())").Replace("{ save(self, name) }", "{ save(self, name); }");
        var tracer = new SdkTracer(workspace);

        TraceRust(tracer, workspace, "crates/vault/src/lib.rs", head);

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

        TraceRust(tracer, workspace, "crates/core/src/pin.rs", Settings.Replace("\"pin\"", "\"pin_v2\""));

        Assert.Equal(["PinClient.set  [wasm]"], Exports(tracer.Report()));
    }

    [Fact]
    public void TraitWithOneImpl_IsCalledThroughGenericCode_AndAProcMacroImplsMethodsStillExport()
    {
        const string Ipc = """
            pub trait Crypto { fn send(&self); }
            pub struct Noise;
            impl Crypto for Noise { fn send(&self) { } }
            pub trait Client { fn send(&self); }
            pub struct ClientImpl<C> { crypto: C }
            impl<C> Client for ClientImpl<C> where C: Crypto { fn send(&self) { self.crypto.send() } }
            pub struct JsClient { client: Box<dyn Client> }
            #[bitwarden_ffi::wasm_export]
            impl JsClient {
                pub fn new() -> JsClient { JsClient { client: Box::new(ClientImpl { crypto: Noise }) } }
                pub fn send(&self) { self.client.send() }
            }
            """;
        const string Path = "crates/ipc/src/lib.rs";
        var index = new ScipBuilder() // rust-analyzer has no definitions for the methods #[wasm_export] rewrites
            .Define(Path, Ipc, "Crypto", "ipc Crypto#").Define(Path, Ipc, "Noise", "ipc Noise#")
            .Define(Path, Ipc, "Client", "ipc Client#").Define(Path, Ipc, "ClientImpl", "ipc ClientImpl#").Define(Path, Ipc, "JsClient", "ipc JsClient#")
            .DefineAt(Path, Ipc, "send(&self); }", "ipc Crypto#send().")
            .DefineAt(Path, Ipc, "send(&self) { }", "ipc impl#[Noise][Crypto]send().")
            .DefineAt(Path, Ipc, "send(&self) { self.crypto", "ipc impl#[ClientImpl][Client]send().")
            .Reference(Path, Ipc, "Crypto for", "ipc Crypto#").Reference(Path, Ipc, "Noise {", "ipc Noise#")
            .Reference(Path, Ipc, "Client for", "ipc Client#").Reference(Path, Ipc, "ClientImpl<C> where", "ipc ClientImpl#")
            .Reference(Path, Ipc, "Crypto { fn send(&self) { self", "ipc Crypto#")
            .Reference(Path, Ipc, "send() } }", "ipc Crypto#send().")
            .Reference(Path, Ipc, "Client> }", "ipc Client#")
            .Reference(Path, Ipc, "JsClient {\n", "ipc JsClient#")
            .Reference(Path, Ipc, "Noise }", "ipc Noise#")
            .Reference(Path, Ipc, "send() }\n}", "ipc Client#send().")
            .Build();
        var tracer = new SdkTracer(new RustWorkspace(index, new Dictionary<string, string> { [Path] = Ipc }));

        tracer.Trace("Noise::send", Path, ["rust-analyzer cargo ipc 1.0.0 impl#[Noise][Crypto]send()."], null);

        // Not JsClient.new: it names Noise, but the one impl's callers are the calls through the trait.
        var hit = Assert.Single(tracer.Report().Hits);
        Assert.Equal("JsClient.send  [wasm]", hit.Export.ToString());
        Assert.Equal(["JsClient::send", "Client::send", "ClientImpl::send", "Crypto::send", "Noise::send"], hit.Chain);
    }

    const string Handlers = """
        pub trait Handler { fn handle(&self); }
        pub trait Erased { fn handle(&self); }
        impl<H> Erased for H where H: Handler { fn handle(&self) { Handler::handle(self) } }
        pub struct Registry { handlers: Vec<Box<dyn Erased>> }
        impl Registry { fn run(&self) { for h in &self.handlers { h.handle() } } }
        #[bitwarden_ffi::wasm_export]
        impl IpcClient {
            pub fn start(&self) { self.registry.run() }
            pub fn register(&self) { self.registry.add(Discover) }
        }
        pub struct Discover;
        impl Handler for Discover { fn handle(&self) { } }
        pub struct Other;
        impl Handler for Other { fn handle(&self) {} }
        """;

    static RustWorkspace HandlerWorkspace() => new(new ScipBuilder()
        .Define("crates/ipc/src/lib.rs", Handlers, "Handler", "ipc Handler#").Define("crates/ipc/src/lib.rs", Handlers, "Erased", "ipc Erased#")
        .Define("crates/ipc/src/lib.rs", Handlers, "Discover", "ipc Discover#").Define("crates/ipc/src/lib.rs", Handlers, "Other", "ipc Other#")
        .Define("crates/ipc/src/lib.rs", Handlers, "run", "ipc impl#[Registry]run().")
        .Define("crates/ipc/src/lib.rs", Handlers, "start", "ipc impl#[IpcClient]start().")
        .Define("crates/ipc/src/lib.rs", Handlers, "register", "ipc impl#[IpcClient]register().")
        .DefineAt("crates/ipc/src/lib.rs", Handlers, "handle(&self); }\npub trait", "ipc Handler#handle().")
        .DefineAt("crates/ipc/src/lib.rs", Handlers, "handle(&self); }\nimpl", "ipc Erased#handle().")
        .DefineAt("crates/ipc/src/lib.rs", Handlers, "handle(&self) { Handler", "ipc impl#[H][Erased]handle().")
        .DefineAt("crates/ipc/src/lib.rs", Handlers, "handle(&self) { } }", "ipc impl#[Discover][Handler]handle().")
        .Reference("crates/ipc/src/lib.rs", Handlers, "Handler for Discover", "ipc Handler#").Reference("crates/ipc/src/lib.rs", Handlers, "Discover {", "ipc Discover#")
        .Reference("crates/ipc/src/lib.rs", Handlers, "Handler for Other", "ipc Handler#")
        .Reference("crates/ipc/src/lib.rs", Handlers, "Erased for H", "ipc Erased#").Reference("crates/ipc/src/lib.rs", Handlers, "Handler { fn handle(&self) { Handler", "ipc Handler#")
        .Reference("crates/ipc/src/lib.rs", Handlers, "handle(self)", "ipc Handler#handle().")
        .Reference("crates/ipc/src/lib.rs", Handlers, "Erased>>", "ipc Erased#")
        .Reference("crates/ipc/src/lib.rs", Handlers, "handle() }", "ipc Erased#handle().")
        .Reference("crates/ipc/src/lib.rs", Handlers, "run() }", "ipc impl#[Registry]run().")
        .Reference("crates/ipc/src/lib.rs", Handlers, "Discover) }", "ipc Discover#")
        .Build(), new Dictionary<string, string> { ["crates/ipc/src/lib.rs"] = Handlers });

    [Fact]
    public void ImplOfATraitWithManyImpls_IsCalledThroughABlanketAdapterHeldAsDyn()
    {
        var tracer = new SdkTracer(HandlerWorkspace());

        tracer.Trace("Discover::handle", null, ["rust-analyzer cargo ipc 1.0.0 impl#[Discover][Handler]handle()."], null);

        // register names Discover (the self type); start runs it through the adapter and the dyn registry.
        Assert.Equal(["IpcClient.register  [wasm]", "IpcClient.start  [wasm]"], Exports(tracer.Report()));
        Assert.Equal(["IpcClient::start", "Registry::run", "Erased::handle", "H::handle", "Discover::handle"],
            tracer.Report().Hits.Single(h => h.Export.Name == "IpcClient.start").Chain);
    }

    [Fact]
    public void AddedImplOfATraitHeldAsDyn_RunsWhereCodeCallsThroughIt()
    {
        var workspace = HandlerWorkspace();
        var head = Handlers + "pub struct Direct;\nimpl Erased for Direct { fn handle(&self) { } }\n";
        var tracer = new SdkTracer(workspace);

        TraceRust(tracer, workspace, "crates/ipc/src/lib.rs", head);

        Assert.Equal(["IpcClient.start  [wasm]"], Exports(tracer.Report()));
    }
}

