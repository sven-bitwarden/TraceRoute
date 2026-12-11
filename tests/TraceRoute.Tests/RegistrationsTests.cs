using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Tests;

public class RegistrationsTests
{
    const string Di = """
        namespace Microsoft.Extensions.DependencyInjection;
        public interface IServiceCollection { }
        public static class ServiceCollectionExtensions
        {
            public static IServiceCollection AddScoped<TService, TImplementation>(this IServiceCollection services) where TImplementation : TService => services;
        }
        """;

    const string Helper = """
        using Microsoft.Extensions.DependencyInjection;
        namespace Core;
        public interface IFoo { } public class Foo : IFoo { }
        public static class CoreServices { public static void AddCore(this IServiceCollection services) { services.AddScoped<IFoo, Foo>(); } }
        """;

    [Theory]
    [InlineData("Core", "IFoo")] // the helper's registrations
    [InlineData("Api", null)] // another project's helper is in another compilation: not followed
    public async Task ACallToARegistrationHelper_IsItsRegistrations_InTheSameProject(string project, string? service)
    {
        var solution = TestSolution.Create(("Core", "Core/Di.cs", Di), ("Core", "Core/CoreServices.cs", Helper), (project, $"{project}/Startup.cs", """
            using Core;
            using Microsoft.Extensions.DependencyInjection;
            public static class Startup { public static void Configure(IServiceCollection services) { services.AddCore(); } }
            """));
        var document = solution.Projects.Single(p => p.Name == project).Documents.Single(d => d.Name == "Startup.cs");
        var statement = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!.DescendantNodes().OfType<ExpressionStatementSyntax>().Single();

        Assert.Equal(service, Registrations.ServicesIn(statement, (await document.GetSemanticModelAsync(TestContext.Current.CancellationToken))!)?.Single().Name);
    }
}
