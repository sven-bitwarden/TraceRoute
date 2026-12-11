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
            public static void TryAddEnumerable(this IServiceCollection services, System.Collections.Generic.IEnumerable<ServiceDescriptor> descriptors) { }
        }
        public class ServiceDescriptor { public static ServiceDescriptor Scoped<TService, TImplementation>() where TImplementation : TService => new(); }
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

        Assert.Equal(service, Registrations.ServicesIn(statement, (await document.GetSemanticModelAsync(TestContext.Current.CancellationToken))!)?.Single().Service.Name);
    }

    [Theory]
    [InlineData("if (on) { services.AddScoped<IFoo, Foo>(); } else { services.AddScoped<IFoo, OtherFoo>(); }", "IFoo:Foo,IFoo:OtherFoo")]
    [InlineData("services.TryAddEnumerable([ServiceDescriptor.Scoped<IFoo, Foo>(), ServiceDescriptor.Scoped<IFoo, OtherFoo>()]);", "IFoo:Foo,IFoo:OtherFoo")]
    [InlineData("if (on) { services.AddScoped<IFoo, Foo>(); } else { System.Console.WriteLine(); }", null)]
    public async Task ConditionalRegistrations_AndServiceDescriptorsAdded_AreRegistrations(string statement, string? registered)
    {
        var solution = TestSolution.Create(("Core", "Core/Di.cs", Di), ("Core", "Core/Startup.cs", $$"""
            using Microsoft.Extensions.DependencyInjection;
            public interface IFoo { } public class Foo : IFoo { } public class OtherFoo : IFoo { }
            public static class Startup { public static void Configure(IServiceCollection services, bool on) { {{statement}} } }
            """));
        var document = solution.Projects.Single().Documents.Single(d => d.Name == "Startup.cs");
        var body = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single().Body!;

        var services = Registrations.ServicesIn(body.Statements.Single(), (await document.GetSemanticModelAsync(TestContext.Current.CancellationToken))!);

        Assert.Equal(registered, services is null ? null : string.Join(",", services.Select(s => $"{s.Service.Name}:{s.Implementation?.Name}")));
    }
}
