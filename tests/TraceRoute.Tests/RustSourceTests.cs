using TraceRoute.Sdk;

namespace TraceRoute.Tests;

public class RustSourceTests
{
    const string Source = """
        //! Folders.
        use crate::{Folder, api::{FoldersApi as Api, self}};

        /// A client. The brace in "this } string" and '}' must not end anything.
        #[cfg_attr(feature = "wasm", wasm_bindgen)]
        pub struct FoldersClient<'a> { name: &'a str }

        #[bitwarden_ffi::wasm_export]
        impl<'a> FoldersClient<'a> {
            pub async fn create(&self, raw: &str) -> Result<(), Error> {
                let s = r#"not } the end"#;
                let c = '{';
                Ok(())
            }
            fn helper(&self) {}
        }

        impl<T: Clone> From<Vec<T>> for crate::models::Folder where T: Send {
            fn from(value: Vec<T>) -> Self { todo!() }
        }

        extern "C" {
            fn imported(x: u32);
        }

        macro_rules! require { ($e:expr) => { $e.unwrap() }; }

        #[cfg(test)]
        mod tests {
            #[test]
            fn works() {}
        }
        """;

    [Fact]
    public void Parse_FindsItemsWithSpansAttributesAndImplParts()
    {
        var items = RustSource.Parse(Source);

        Assert.Equal(["use", "struct", "impl", "impl", "extern", "macro", "mod"], items.Select(i => i.Kind));
        var client = items[1];
        Assert.Equal(("FoldersClient", true, 5), (client.Name, client.IsPublic, client.NamePos.Line));
        Assert.Equal("# [ cfg_attr ( feature = \"wasm\" , wasm_bindgen ) ]", client.Attributes.Single());

        var inherent = items[2];
        Assert.Equal(("FoldersClient", null), (inherent.Name, inherent.Trait));
        Assert.Equal(["create", "helper"], inherent.Children.Select(c => c.Name));
        Assert.Equal((9, 13), (inherent.Children[0].Start.Line, inherent.Children[0].End.Line));

        var conversion = items[3];
        Assert.Equal(("Folder", "From"), (conversion.Name, conversion.Trait));
        var line = Source.Split('\n')[17];
        Assert.Equal(new Pos(17, line.IndexOf("Folder ", StringComparison.Ordinal)), conversion.SelfPos);
        Assert.Equal(["from"], conversion.Children.Select(c => c.Name));

        Assert.Equal("require", items[5].Name);
        Assert.True(items[6].IsTest);
        Assert.True(items[6].Children.Single().IsTest);
    }

    [Theory]
    [InlineData("#[cfg(any(test, feature = \"test-support\"))]", true)]
    [InlineData("#[cfg(any(test, feature = \"wasm\"))]", false)]
    [InlineData("#[cfg(feature = \"test-support\")]", false)]
    public void TestSupportCode_IsTestCode(string attribute, bool isTest) =>
        Assert.Equal(isTest, RustSource.Parse($"{attribute}\npub struct Fake;").Single().IsTest);

    [Fact]
    public void Exports_AreTheFunctionsOfMarkedImplsAndFunctions_PublicForWasm_NotImportsOrForeignTraits()
    {
        var file = new RustFile("crates/x/src/lib.rs", """
            #[bitwarden_ffi::wasm_export]
            impl FoldersClient { pub fn create(&self) {} fn private(&self) {} }
            #[uniffi::export(async_runtime = "tokio")]
            impl CiphersClient { pub async fn list(&self) {} async fn get(&self) {} }
            #[cfg_attr(feature = "wasm", wasm_bindgen(js_name = generateKey))]
            pub fn generate_key() {}
            #[wasm_bindgen]
            extern "C" { pub fn log(s: &str); }
            #[bitwarden_ffi::wasm_import]
            impl JsCallbacks { pub fn call(&self) {} }
            #[uniffi::export(with_foreign)]
            pub trait Repository { fn get(&self); }
            impl Display for FoldersClient { fn fmt(&self) {} }
            #[cfg_attr(feature = "wasm", wasm_bindgen)]
            #[cfg_attr(feature = "uniffi", uniffi::export)]
            impl SyncClient { pub fn on_sync(&self) {} }
            """, null);

        Assert.Equal(["FoldersClient.create  [wasm]", "CiphersClient.list  [uniffi]", "CiphersClient.get  [uniffi]", "generate_key  [wasm]", "SyncClient.on_sync  [uniffi]", "SyncClient.on_sync  [wasm]"],
            file.Exports().Select(e => e.Export.ToString()));
    }

    [Fact]
    public void Compare_IgnoresCommentsAndTests_AndAnImplHeaderChangeChangesItsMembers()
    {
        var old = RustSource.Parse("""
            impl A { fn a(&self) { 1 } fn b(&self) {} }
            impl From<X> for E { fn from(x: X) -> Self { E } }
            impl From<Y> for E { fn from(y: Y) -> Self { E } }
            fn c() {}
            #[cfg(test)] mod tests { fn t() {} }
            """);
        var @new = RustSource.Parse("""
            #[wasm_export] impl A { fn a(&self) { 1 } fn b(&self) {} }
            impl From<W> for E { fn from(w: W) -> Self { E } }
            impl From<X> for E { fn from(x: X) -> Self { E } }
            impl From<Y> for E { fn from(y: Y) -> Self { /* comment */ E } }
            fn c() { 2 }
            #[cfg(test)] mod tests { fn t() { 3 } }
            """);

        var changes = RustDiff.Compare("lib.rs", old, @new);

        Assert.Equal(["modified A::a", "modified A::b", "modified c", "added E::from"], changes.Select(c => $"{c.Kind} {c.Display}"));
    }

    [Fact]
    public void Imports_MapEachNameToItsPath_SoARebindingShows()
    {
        var imports = RustDiff.Imports(RustSource.Parse("use crate::{Folder, api::{FoldersApi as Api, self}, models::*};\nuse std::sync::Arc;"));

        Assert.Equal(new Dictionary<string, string> { ["Folder"] = "crate::Folder", ["Api"] = "crate::api::FoldersApi", ["Arc"] = "std::sync::Arc" }, imports);
    }
}
