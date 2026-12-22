using System;
using System.Collections.Generic;
using System.IO;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading;
using Soenneker.JsonSchema.ToCSharp;
using Soenneker.JsonSchema.ToCSharp.Abstract;

namespace Soenneker.Contexor.Builder.Internal;

internal sealed class SchemaEmitter
{
    private readonly ContexorBuilderOptions _options;
    private readonly JsonSchemaToCSharpResult _result;
    private readonly Dictionary<JsonNode, string> _pointers = new();

    internal SchemaEmitter(JsonObject document, ContexorBuilderOptions options, IJsonSchemaToCSharp jsonSchemaToCSharp, CancellationToken ct)
    {
        CSharpNames.Validate(options.Namespace, nameof(options.Namespace), true);
        CSharpNames.Validate(options.ClientName, nameof(options.ClientName));
        if (options.ClientName is "OptionalConverter" or "JsonTypeCache" or "Optional" or "OptionalConverterFactory" or "Models" or "SchemaJsonContext" ||
            options.ClientName.StartsWith("IOptional", StringComparison.Ordinal))
            throw new ArgumentException("The client name conflicts with generated infrastructure.", nameof(options.ClientName));
        _options = options;
        JsonObject definitions = document["definitions"]!.AsObject();
        var names = new HashSet<string>(definitions.Count, StringComparer.Ordinal);
        var parameters = new List<(JsonObject Properties, string Name)>();
        foreach ((string name, JsonNode? node) in definitions)
        {
            names.Add(name);
            if (node != null) _pointers[node] = Pointer(name);
        }

        // Give inline protocol parameters a public type mapping, and make envelopes
        // reference that same model so optional converter registrations also agree.
        foreach (string group in new[] { "ClientRequest", "ClientNotification", "ServerNotification", "ServerRequest" })
        {
            if (document["definitions"]![group] is not JsonObject original) continue;
            JsonArray? branches = original["oneOf"] as JsonArray;
            int count = branches?.Count ?? 1;
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                JsonObject envelope = branches == null ? original : branches[i]!.AsObject();
                JsonNode? properties = envelope["properties"];
                JsonNode? parameter = properties?["params"];
                if (parameter == null || parameter["type"]?.ToString() == "null") continue;
                JsonNode? method = properties?["method"];
                string wire = method?["const"]?.GetValue<string>() ?? method?["enum"]?[0]?.GetValue<string>() ?? group;
                string name = CSharpNames.Unique(CSharpNames.Identifier(wire) + "Params", names);
                string pointer = Pointer(name);
                _pointers[parameter] = pointer;
                properties!["params"] = new JsonObject { ["$ref"] = pointer };
                definitions[name] = parameter;
                parameters.Add((properties.AsObject(), name));
            }
        }
        document["$ref"] = Pointer("ClientRequest");
        string json = document.ToJsonString();
        // Restore the original parameter references for protocol response inference.
        for (int i = parameters.Count - 1; i >= 0; i--)
        {
            (JsonObject properties, string name) = parameters[i];
            JsonNode? parameter = definitions[name];
            definitions.Remove(name);
            properties["params"] = parameter;
        }

        _result = jsonSchemaToCSharp.Generate(json, new JsonSchemaToCSharpOptions
        {
            Namespace = options.Namespace,
            FailOnUntypedSchemas = options.FailOnUntypedSchemas,
            InferTypesFromKeywords = false
        }, ct);
    }

    internal string GetType(JsonNode schema, string name)
    {
        string pointer = _pointers.TryGetValue(schema, out string? mapped) ? mapped
            : schema["$ref"]?.GetValue<string>() ?? throw new ArgumentException("Missing protocol schema mapping: " + name);
        return _result.NamedTypes[pointer];
    }

    internal string GetNamedType(string name) => _result.NamedTypes[Pointer(name)];

    internal ContexorBuildResult Finish(out Dictionary<string, string> files)
    {
        files = new Dictionary<string, string>(_result.Files.Count + 10, StringComparer.Ordinal);
        foreach ((string path, string content) in _result.Files)
            files.Add(path, content);
        // Preserve the existing public serialization context name.
        foreach (string name in new[] { "SchemaJsonContext.cs", "JsonTypes.cs", "JsonTypeCache.cs" })
        {
            string source = files[name].Replace("class SchemaJsonContext :", "class RpcJsonContext :", StringComparison.Ordinal)
                .Replace("SchemaJsonContext.Default", "RpcJsonContext.Default", StringComparison.Ordinal);
            files.Remove(name);
            files[name == "SchemaJsonContext.cs" ? "RpcJsonContext.cs" : name] = source;
        }
        files["PooledJsonBuffer.cs"] = Template("PooledJsonBuffer").Replace("@@NAMESPACE@@", _options.Namespace);
        return new ContexorBuildResult(files, "global::" + _options.Namespace + "." + _options.ClientName, _result.Diagnostics);
    }

    private static string Pointer(string name) => "#/definitions/" + name.Replace("~", "~0").Replace("/", "~1");

    private static readonly ConcurrentDictionary<string, string> _templates = new(StringComparer.Ordinal);

    internal static string Template(string name) => _templates.GetOrAdd(name, static key =>
    {
        using Stream stream = typeof(SchemaEmitter).Assembly.GetManifestResourceStream("Contexor.Templates." + key + ".txt")
            ?? throw new InvalidOperationException("Missing generation template: " + key);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });
}
