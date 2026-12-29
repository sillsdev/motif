using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using SIL.Motif.Cli;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class CommandResponseTextRenderingCoverageTests
{
    [Fact]
    public void OnlyCommandTextRendererExposesAGenericCommandOutcomeRenderer()
    {
        var genericRenderers = typeof(CommandTextRenderer).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Where(method => method.IsGenericMethodDefinition &&
                    method.GetParameters().Any(parameter =>
                        parameter.ParameterType.IsGenericType &&
                        parameter.ParameterType.GetGenericTypeDefinition() == typeof(CommandOutcome<>)))
                .Select(method => $"{type.FullName}.{method.Name}"))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal([$"{typeof(CommandTextRenderer).FullName}.{nameof(CommandTextRenderer.Render)}"], genericRenderers);
    }

    [Fact]
    public void UnknownAbstractResponseTypesFailInsteadOfBeingTreatedAsConcrete()
    {
        Assert.Throws<InvalidOperationException>(() => ConcreteResponseTypes(typeof(UnregisteredResponse)));
    }

    [Fact]
    public void EveryCliCommandResponseHasATextRenderer()
    {
        var commands = CommandCatalog.CliCommands;
        Assert.NotEmpty(commands);

        // A subject read and an explain print their own text, so their JSON object answer has no registered renderer.
        var responseTypes = commands.Where(command => command.Name is not ("query subject" or "explain"))
            .Select(command => command.ResponseType)
            .SelectMany(ConcreteResponseTypes)
            .Distinct()
            .ToArray();
        Assert.NotEmpty(responseTypes);
        Assert.All(responseTypes, responseType => Assert.False(responseType.IsAbstract || responseType.IsInterface));

        var missing = responseTypes
            .Where(responseType => !HasTextRenderer(typeof(CommandTextRenderer), responseType))
            .Select(responseType => responseType.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0,
            "CLI command response types with no text rendering: " + string.Join(", ", missing));
    }

    private static bool HasTextRenderer(Type rendererType, Type responseType)
    {
        object response;
        try
        {
            response = RuntimeHelpers.GetUninitializedObject(responseType);
        }
        catch (MemberAccessException)
        {
            return false;
        }
        var outcomeType = typeof(CommandOutcome<>).MakeGenericType(responseType);
        var outcome = outcomeType.GetMethod(nameof(CommandOutcome<object>.Success))!.Invoke(null, [response]);
        var render = rendererType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == nameof(CommandTextRenderer.Render) && method.IsGenericMethodDefinition)
            .MakeGenericMethod(responseType);

        try
        {
            var arguments = render.GetParameters().Select(parameter => parameter.Position switch
            {
                0 => outcome,
                1 => false,
                _ => parameter.DefaultValue,
            }).ToArray();
            render.Invoke(null, arguments);
            return true;
        }
        catch (TargetInvocationException exception) when (
            exception.InnerException is NotSupportedException unsupported &&
            unsupported.Message.StartsWith("No text rendering registered for", StringComparison.Ordinal))
        {
            return false;
        }
        catch (TargetInvocationException)
        {
            return true;
        }
    }

    private static Type[] ConcreteResponseTypes(Type responseType)
    {
        if (!responseType.IsAbstract && !responseType.IsInterface) return [responseType];

        var concreteTypes = responseType.GetCustomAttributes<JsonDerivedTypeAttribute>()
            .Select(attribute => attribute.DerivedType)
            .Where(candidate => candidate.IsClass && !candidate.IsAbstract && responseType.IsAssignableFrom(candidate))
            .ToArray();
        if (concreteTypes.Length == 0 && responseType.GetCustomAttribute<JsonConverterAttribute>() is not null)
            concreteTypes = responseType.Assembly.GetTypes()
                .Where(candidate => candidate.IsClass && !candidate.IsAbstract && responseType.IsAssignableFrom(candidate))
                .ToArray();
        if (concreteTypes.Length == 0)
            throw new InvalidOperationException(
                $"Abstract CLI response '{responseType.FullName}' has no explicit concrete response types.");
        return concreteTypes;
    }

    private abstract record UnregisteredResponse;
}
