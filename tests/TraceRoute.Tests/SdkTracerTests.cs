using System.Text;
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

    /// <summary>Writes SCIP protobuf: definitions with their item's span as the enclosing range, and references.</summary>
    sealed class ScipBuilder
    {
        readonly Dictionary<string, List<byte[]>> documents = [];

        public ScipBuilder Define(string path, string text, string name, string symbol)
        {
            var item = RustSource.Parse(text).SelectMany(i => i.Descendants().Prepend(i)).First(i => i.Name == name && i.Kind != "impl");
            return Add(path, symbol, 1, item.NamePos, name.Length, [item.Start.Line, item.Start.Column, item.End.Line, item.End.Column + 1]);
        }

        public ScipBuilder Reference(string path, string text, string needle, string symbol, int occurrence = 1)
        {
            var at = -1;
            for (var n = 0; n < occurrence; n++) at = text.IndexOf(needle, at + 1, StringComparison.Ordinal);
            var line = text[..at].Count(c => c == '\n');
            var pos = new Pos(line, at - (text.LastIndexOf('\n', Math.Max(at - 1, 0)) + 1));
            return Add(path, symbol, 0, pos, needle.TakeWhile(char.IsLetterOrDigit).Count(), []);
        }

        ScipBuilder Add(string path, string symbol, int roles, Pos pos, int length, int[] enclosing)
        {
            var occurrence = new List<byte>();
            Field(occurrence, 1, Packed([pos.Line, pos.Column, pos.Column + length]));
            Field(occurrence, 2, Encoding.UTF8.GetBytes($"rust-analyzer cargo {symbol.Replace(" ", " 1.0.0 ")}"));
            if (roles != 0) Varint(occurrence, 3 << 3, roles);
            if (enclosing.Length > 0) Field(occurrence, 7, Packed(enclosing));
            if (!documents.TryGetValue(path, out var list)) documents[path] = list = [];
            list.Add([.. occurrence]);
            return this;
        }

        public ScipIndex Build()
        {
            var index = new List<byte>();
            foreach (var (path, occurrences) in documents)
            {
                var document = new List<byte>();
                Field(document, 1, Encoding.UTF8.GetBytes(path));
                foreach (var occurrence in occurrences) Field(document, 2, occurrence);
                Field(index, 2, [.. document]);
            }
            var file = Path.GetTempFileName();
            File.WriteAllBytes(file, [.. index]);
            try
            {
                return ScipIndex.Load(file);
            }
            finally
            {
                File.Delete(file);
            }
        }

        static byte[] Packed(int[] values)
        {
            var bytes = new List<byte>();
            foreach (var value in values) Raw(bytes, (ulong)value);
            return [.. bytes];
        }

        static void Field(List<byte> into, int field, byte[] value)
        {
            Raw(into, (ulong)(field << 3 | 2));
            Raw(into, (ulong)value.Length);
            into.AddRange(value);
        }

        static void Varint(List<byte> into, int key, int value)
        {
            Raw(into, (ulong)key);
            Raw(into, (ulong)value);
        }

        static void Raw(List<byte> into, ulong value)
        {
            for (; value >= 0x80; value >>= 7) into.Add((byte)(value | 0x80));
            into.Add((byte)value);
        }
    }
}
