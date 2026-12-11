using TraceRoute.Analysis;

namespace TraceRoute.Tests;

public class SqlObjectsTests
{
    const string Table = """
        CREATE TABLE [dbo].[Item] (
            [Id]   INT NOT NULL,
            [Name] NVARCHAR (50) NULL
        );
        """;

    static readonly string[] Scripts =
    [
        Table,
        "CREATE VIEW [dbo].[ItemView] AS SELECT * FROM [dbo].[Item]",
        "CREATE PROCEDURE [dbo].[Item_ReadById] AS SELECT * FROM [dbo].[ItemView]",
        "CREATE PROCEDURE [dbo].[Item_ReadName] AS SELECT [Name] FROM [dbo].[Item]",
        "CREATE PROCEDURE [dbo].[Item_Create] AS INSERT INTO [dbo].[Item] ([Id]) VALUES (1)",
        "CREATE PROCEDURE [dbo].[Item_Rename] AS UPDATE [dbo].[Item] SET [Name] = 'x'",
        "CREATE PROCEDURE [dbo].[Item_Count] AS SELECT COUNT(*) FROM [dbo].[Thing]",
    ];

    [Fact]
    public void ChangedColumn_ReachesEveryObjectThatUsesTheTable()
    {
        var affected = SqlObjects.Affected(["Item"], SqlObjects.AddedColumns(Table, Table.Replace("NVARCHAR (50)", "NVARCHAR (100)")), Scripts);

        Assert.Equal(["Item", "ItemView", "Item_Create", "Item_ReadById", "Item_ReadName", "Item_Rename"], affected);
    }

    [Fact]
    public void Comments_DontUseAnything()
    {
        string[] scripts =
        [
            "CREATE TABLE [dbo].[Thing] ([Id] INT) -- Item_Rename deletes these\n",
            "/* reads [dbo].[Item] */ CREATE PROCEDURE [dbo].[Thing_Read] AS SELECT * FROM [dbo].[Thing]",
        ];

        Assert.Equal(["Item_Rename"], SqlObjects.Affected(["Item_Rename"], null, scripts));
        Assert.Equal(["Item"], SqlObjects.Affected(["Item"], null, scripts));
        Assert.Equal(["Item"], SqlObjects.Defined("-- CREATE VIEW [dbo].[Old]\nCREATE TABLE [dbo].[Item] ([Id] INT)"));
    }

    [Fact]
    public void AddedColumn_ReachesInsertsAndWhatNamesIt_NotOtherReadersOrWriters()
    {
        var after = Table.Replace("NULL\n", "NULL,\n    [Note] NVARCHAR (MAX) NULL\n");

        var affected = SqlObjects.Affected(["Item"], SqlObjects.AddedColumns(Table, after), [.. Scripts, "CREATE PROCEDURE [dbo].[Item_SetNote] AS SELECT [Note] FROM [dbo].[Item]"]);

        Assert.Equal(["Item", "Item_Create", "Item_SetNote"], affected);
    }

    [Fact]
    public void AddedViewColumn_ReachesNeitherTheTableItComesFromNorTheViewsReaders()
    {
        const string view = "CREATE VIEW [dbo].[ItemView] AS\nSELECT\n    [Id],\n    [Name]\nFROM [dbo].[Item]";
        const string table = "CREATE TABLE [dbo].[Item] (\n    [Id] INT NOT NULL,\n    [Name] NVARCHAR (50) NULL,\n    [Note] NVARCHAR (MAX) NULL\n);";
        string[] scripts = [table, view, "CREATE PROCEDURE [dbo].[Item_ReadById] AS SELECT * FROM [dbo].[ItemView]"];

        var affected = SqlObjects.Affected(["ItemView"], SqlObjects.AddedColumns(view, view.Replace("[Name]\n", "[Name],\n    [Note]\n")), scripts);

        Assert.Equal(["ItemView"], affected);
    }

    [Fact]
    public void AddedConstraint_IsNotAnAddedColumn()
    {
        var after = Table.Replace("NULL\n", "NULL,\n    CONSTRAINT [PK_Item] PRIMARY KEY ([Id])\n");

        Assert.Contains("Item_ReadName", SqlObjects.Affected(["Item"], SqlObjects.AddedColumns(Table, after), Scripts));
    }

    [Theory]
    [InlineData("    [Note] NVARCHAR (MAX) NULL", "Note")]
    [InlineData("    [Note]", "Note")]
    [InlineData("    O.[Note]", "Note")]
    [InlineData("    O.[Text] AS [Note]", "Note")]
    [InlineData("    [dbo].[Other] O", null)]
    [InlineData("    LEFT JOIN [dbo].[Other] O ON O.[Id] = I.[Id]", null)]
    public void AddedColumns_AreLinesThatOnlyNameAColumn(string line, string? column)
    {
        const string before = "CREATE VIEW [dbo].[ItemView] AS\nSELECT\n    I.[Id]\nFROM [dbo].[Item] I";

        var added = SqlObjects.AddedColumns(before, before.Replace("    I.[Id]\n", $"    I.[Id],\n{line}\n"));

        Assert.Equal(column, added?.Single());
    }

    [Theory]
    [InlineData("CREATE NONCLUSTERED INDEX [IX_Item_Name]\n    ON [dbo].[Item] ([Name] ASC)\n    INCLUDE ([Id]);", true)]
    [InlineData("-- speeds up the name lookup\nCREATE INDEX [IX_Item_Name] ON [dbo].[Item] ([Name]);", true)]
    [InlineData("CREATE UNIQUE NONCLUSTERED INDEX [IX_Item_Name] ON [dbo].[Item] ([Name]);", false)]
    [InlineData("CREATE CLUSTERED INDEX [IX_Item_Name] ON [dbo].[Item] ([Name]);", false)]
    [InlineData("CREATE NONCLUSTERED INDEX [IX_Item_Name] ON [dbo].[Item] ([Name]);\nGO\n\nALTER TABLE [dbo].[Item] ADD [Note] INT NULL;", false)]
    public void OnlyIndexes_IsANewNonUniqueNonclusteredIndexAndNothingElse(string batch, bool only)
    {
        const string table = "CREATE TABLE [dbo].[Item] (\n    [Id] INT NOT NULL,\n    [Name] NVARCHAR (50) NULL\n);\nGO\n";

        Assert.Equal(only, SqlObjects.OnlyIndexes(table, $"{table}\n{batch}\nGO\n"));
        Assert.Equal(only, SqlObjects.OnlyIndexes($"{table}\n{batch}\nGO\n", table));
    }

    [Fact]
    public void OnlyIndexes_NeedsAChange()
    {
        const string table = "CREATE TABLE [dbo].[Item] ([Id] INT NOT NULL);\nGO\n";

        Assert.False(SqlObjects.OnlyIndexes(table, table + "-- a comment\n"));
    }
}
