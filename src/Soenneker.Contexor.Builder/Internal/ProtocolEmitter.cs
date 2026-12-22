using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Soenneker.JsonSchema.ToCSharp.Abstract;
using Soenneker.Utils.PooledStringBuilders;

namespace Soenneker.Contexor.Builder.Internal;

internal sealed class ProtocolEmitter
{
    private readonly JsonObject _document;
    private readonly ContexorBuilderOptions _options;
    private readonly IJsonSchemaToCSharp _jsonSchemaToCSharp;
    private readonly CancellationToken _ct;
    private readonly List<string> _diagnostics = [];

    internal ProtocolEmitter(JsonObject document, ContexorBuilderOptions options, IJsonSchemaToCSharp jsonSchemaToCSharp, CancellationToken ct)
    {
        _document = document;
        _options = options;
        _jsonSchemaToCSharp = jsonSchemaToCSharp;
        _ct = ct;
        if (document["definitions"] is not JsonObject definitions || definitions["ClientRequest"] is not JsonObject)
            throw new ArgumentException("Expected a JSON Schema protocol bundle containing definitions.ClientRequest.");
        foreach (string supplemental in options.SupplementalSchemaJson)
        {
            JsonObject extra = JsonNode.Parse(supplemental)?["definitions"] as JsonObject
                               ?? throw new ArgumentException("Supplementary schemas must contain definitions.");
            ImportDefinitions(extra, definitions);
        }
        if (new[] { "IJsonRpcTransport", "JsonRpcTransport", "StreamJsonRpcTransport", "WebSocketJsonRpcTransport", "JsonRpcException", "JsonRpcProtocolException", "UnionMatchers", "RpcJsonContext", "JsonTypes", "PooledJsonBuffer" }.Contains(options.ClientName))
            throw new ArgumentException("ClientName conflicts with generated infrastructure.");
    }

    internal static void ImportDefinitions(JsonObject source, JsonObject destination)
    {
        var imports = new List<(string Name, string Path, JsonNode Schema)>();
        Collect(source, "#/definitions/", imports);
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var import in imports)
        {
            string target = "#/definitions/" + Escape(import.Name);
            if (target != import.Path)
                references.Add(import.Path, target);
        }
        foreach ((string Name, string Path, JsonNode Schema) import in imports)
        {
            if (destination.ContainsKey(import.Name)) continue;
            // Imports come from private, single-use parse trees. Detach without shifting sibling indices.
            import.Schema.Parent!.AsObject()[import.Name] = null;
            if (references.Count != 0)
                RewriteReferences(import.Schema, references);
            destination[import.Name] = import.Schema;
        }
    }

    private static string Escape(string name) => name.Replace("~", "~0").Replace("/", "~1");
    private static void Collect(JsonObject group, string path, List<(string Name, string Path, JsonNode Schema)> imports)
    {
        foreach ((string name, JsonNode? node) in group)
        {
            if (node is JsonObject obj && obj.Count > 0 && !obj.Any(p => p.Key.StartsWith('$') || p.Key is "type" or "oneOf" or "anyOf" or "allOf" or "enum" or "properties" or "title" or "description"))
                Collect(obj, path + Escape(name) + "/", imports);
            else if (node != null) imports.Add((name, path + Escape(name), node));
        }
    }
    private static void RewriteReferences(JsonNode node, Dictionary<string, string> references)
    {
        if (node is JsonObject obj)
        {
            if (obj["$ref"] is JsonValue value && references.TryGetValue(value.GetValue<string>(), out string? replacement)) obj["$ref"] = replacement;
            foreach ((_, JsonNode? child) in obj) if (child != null) RewriteReferences(child, references);
        }
        else if (node is JsonArray array) foreach (JsonNode? child in array) if (child != null) RewriteReferences(child, references);
    }

    internal ContexorBuildResult Generate()
    {
        var models = new SchemaEmitter(_document, _options, _jsonSchemaToCSharp, _ct);
        using var signatures = new PooledStringBuilder(8192);
        using var methods = new PooledStringBuilder(16384);
        using var notifications = new PooledStringBuilder(8192);
        using var requests = new PooledStringBuilder(8192);
        var names = new HashSet<string>(StringComparer.Ordinal)
        { _options.ClientName, "DisposeAsync", "Completion", "UnknownNotification", "Dispatch", "Invoke", "Notify", "ReadResponse", "CreateRequest", "SendNotification" };
        foreach (string group in new[] { "ClientRequest", "ClientNotification", "ServerNotification", "ServerRequest" })
        {
            string? previousWire = null;
            foreach (JsonObject envelope in Envelopes(group).OrderBy(e => WireName(e), StringComparer.Ordinal))
            {
                _ct.ThrowIfCancellationRequested();
                string wire = WireName(envelope);
                if (wire == previousWire) throw new ArgumentException("Duplicate method in " + group + ": " + wire);
                previousWire = wire;
                bool request = group.EndsWith("Request", StringComparison.Ordinal);
                JsonObject properties = envelope["properties"]!.AsObject();
                bool requiresId = false, requiresParams = false;
                if (envelope["required"] is JsonArray required)
                {
                    foreach (JsonNode? field in required)
                    {
                        string key = field!.GetValue<string>();
                        requiresId |= key == "id";
                        requiresParams |= key == "params";
                    }
                }
                if (request && !requiresId) throw new ArgumentException("Request must require id: " + wire);
                JsonNode? parameter = properties["params"];
                bool hasParams = parameter != null && parameter["type"]?.ToString() != "null";
                string identifier = CSharpNames.Identifier(wire);
                string parameterType = hasParams ? models.GetType(parameter!, identifier + "Params") : "global::System.Text.Json.JsonElement";
                string? responseType = request ? models.GetNamedType(ResponseSchemaName(wire, parameter)) : null;
                string name = CSharpNames.Unique(identifier + (group.StartsWith("Client", StringComparison.Ordinal) ? "" : request ? "Handler" : "Received"), names);
                string description = CSharpNames.Xml(envelope["description"]?.ToString() ?? wire);
                signatures.Append("    /// <summary>");
                signatures.Append(description);
                signatures.AppendLine("</summary>");
                if (group.StartsWith("Client", StringComparison.Ordinal))
                {
                    bool optional = hasParams && !requiresParams;

                    string argumentType = optional ? "Optional<" + parameterType + ">" : parameterType;
                    string argument = hasParams ? argumentType + " parameters" + (optional ? " = default" : "") + ", " : "";
                    string returnType = request ? "global::System.Threading.Tasks.ValueTask<" + responseType + ">" : "global::System.Threading.Tasks.ValueTask";
                    string signature = returnType + " " + name + "(" + argument + "global::System.Threading.CancellationToken cancellationToken = default)";
                    signatures.Append("    ");
                    signatures.Append(signature);
                    signatures.AppendLine(";");
                    string payload = hasParams ? (optional ? "parameters.IsDefined ? parameters.Value : default!" : "parameters") : "NullElement";
                    string includeParameters = hasParams ? (optional ? "parameters.IsDefined" : "true") : requiresParams ? "true" : "false";
                    methods.Append("    public ");
                    methods.Append(signature);
                    methods.AppendLine("\n    {\n        cancellationToken.ThrowIfCancellationRequested();");
                    if (hasParams && !optional && !parameterType.EndsWith('?')) methods.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(parameters);");
                    methods.Append("        return ");
                    if (request)
                    {
                        methods.Append("Invoke<");
                        methods.Append(responseType);
                        methods.Append(", ");
                    }
                    else
                        methods.Append("Notify<");
                    methods.Append(parameterType);
                    methods.Append(">(");
                    methods.Append(CSharpNames.Literal(wire));
                    methods.Append(", ");
                    methods.Append(payload);
                    methods.Append(", ");
                    methods.Append(includeParameters);
                    methods.AppendLine(", cancellationToken);\n    }");
                }
                else if (request)
                {
                    string handler = "global::System.Func<" + parameterType + ", global::System.Threading.CancellationToken, global::System.Threading.Tasks.ValueTask<" + responseType + ">>? " + name + " { get; set; }";
                    signatures.Append("    ");
                    signatures.AppendLine(handler);
                    methods.Append("    public ");
                    methods.AppendLine(handler);
                    requests.Append("                case ");
                    requests.Append(CSharpNames.Literal(wire));
                    requests.Append(":\n                {\n                    var handler = ");
                    requests.Append(name);
                    requests.Append(";\n                    if (handler is null) throw new JsonRpcException(-32601, \"No handler registered for \" + method);\n                    var result = await handler(global::System.Text.Json.JsonSerializer.Deserialize(parameters, JsonTypes.Get<");
                    requests.Append(parameterType);
                    requests.Append(">(_options))!, cancellationToken).NoSync();\n                    return global::System.Text.Json.JsonSerializer.SerializeToElement(result, JsonTypes.Get<");
                    requests.Append(responseType);
                    requests.AppendLine(">(_options));\n                }");
                }
                else
                {
                    string eventSignature = "event global::System.Action<" + parameterType + ">? " + name + ";";
                    signatures.Append("    ");
                    signatures.AppendLine(eventSignature);
                    methods.Append("    public ");
                    methods.AppendLine(eventSignature);
                    notifications.Append("                case ");
                    notifications.Append(CSharpNames.Literal(wire));
                    notifications.Append(":\n                    ");
                    notifications.Append(name);
                    notifications.Append("?.Invoke(global::System.Text.Json.JsonSerializer.Deserialize(parameters, JsonTypes.Get<");
                    notifications.Append(parameterType);
                    notifications.AppendLine(">(_options))!);\n                    break;");
                }
            }
        }
        // Emit every named model, including definitions not reachable from method signatures.
        foreach ((string name, JsonNode? schema) in _document["definitions"]!.AsObject().OrderBy(p => p.Key, StringComparer.Ordinal))
            if (schema != null && name is not ("ClientRequest" or "ClientNotification" or "ServerRequest" or "ServerNotification")) models.GetType(schema, name);
        ContexorBuildResult result = models.Finish(out Dictionary<string, string> files);
        files[_options.ClientName + ".cs"] = RenderClient(methods, notifications, requests);
        files["JsonRpcTransport.cs"] = SchemaEmitter.Template("JsonRpcTransport").Replace("@@NAMESPACE@@", _options.Namespace);
        string contract = SchemaEmitter.Template("IProtocolClient")
            .Replace("@@NAMESPACE@@", _options.Namespace).Replace("@@CLIENT@@", _options.ClientName);
        const string marker = "@@SIGNATURES@@";
        int index = contract.IndexOf(marker, StringComparison.Ordinal);
        files["Abstract/I" + _options.ClientName + ".cs"] = string.Concat(contract.AsSpan(0, index), signatures.AsSpan(), contract.AsSpan(index + marker.Length));
        foreach (string type in new[] { "IJsonRpcTransport", "StreamJsonRpcTransport", "WebSocketJsonRpcTransport", "JsonRpcException", "JsonRpcProtocolException" })
            files[(type == "IJsonRpcTransport" ? "Abstract/" : "") + type + ".cs"] = SchemaEmitter.Template(type).Replace("@@NAMESPACE@@", _options.Namespace);
        using var packages = new PooledStringBuilder(1024);
        foreach ((string package, string version) in result.RequiredPackages.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            packages.Append("    <PackageReference Include=\"");
            packages.Append(package);
            packages.Append("\" Version=\"");
            packages.Append(version);
            packages.AppendLine("\" />");
        }
        files[_options.ClientName + ".csproj"] = SchemaEmitter.Template("Project")
            .Replace("@@NAMESPACE@@", _options.Namespace).Replace("@@CLIENT@@", _options.ClientName)
            .Replace("@@PACKAGES@@", packages.ToString().TrimEnd());
        return result with { Files = new ReadOnlyDictionary<string, string>(files), Diagnostics = result.Diagnostics.Concat(_diagnostics).ToArray() };
    }

    private string RenderClient(PooledStringBuilder methods, PooledStringBuilder notifications, PooledStringBuilder requests)
    {
        string template = SchemaEmitter.Template("ProtocolClient");
        using var source = new PooledStringBuilder(template.Length + methods.Length + notifications.Length + requests.Length);
        int offset = 0;
        int index;
        while ((index = template.IndexOf("@@", offset, StringComparison.Ordinal)) >= 0)
        {
            source.Append(template.AsSpan(offset, index - offset));
            int end = template.IndexOf("@@", index + 2, StringComparison.Ordinal);
            switch (template.AsSpan(index + 2, end - index - 2))
            {
                case "NAMESPACE": source.Append(_options.Namespace); break;
                case "CLIENT": source.Append(_options.ClientName); break;
                case "VERSION": source.Append(_options.OmitJsonRpcVersion ? "false" : "true"); break;
                case "METHODS": source.Append(methods.AsSpan()); break;
                case "NOTIFICATIONS": source.Append(notifications.AsSpan()); break;
                case "REQUESTS": source.Append(requests.AsSpan()); break;
                default: throw new InvalidOperationException("Unknown protocol client template marker.");
            }
            offset = end + 2;
        }

        source.Append(template.AsSpan(offset));
        return source.ToString();
    }

    private IEnumerable<JsonObject> Envelopes(string group)
    {
        if (_document["definitions"]![group] is not JsonObject schema)
        {
            if (group != "ClientRequest") _diagnostics.Add(group + " is absent; its typed messages cannot be generated. Supply supplementary definitions if required.");
            return [];
        }
        return schema["oneOf"] is JsonArray branches ? branches.Select(b => b!.AsObject()) : [schema];
    }
    private static string WireName(JsonObject envelope)
    {
        JsonNode? method = envelope["properties"]?["method"];
        string? name = method?["const"]?.GetValue<string>() ?? (method?["enum"] is JsonArray { Count: 1 } values ? values[0]?.GetValue<string>() : null);
        return !string.IsNullOrWhiteSpace(name) ? name : throw new ArgumentException("Envelope method must be a single string enum or const.");
    }
    private string ResponseSchemaName(string method, JsonNode? parameter)
    {
        JsonObject definitions = _document["definitions"]!.AsObject();
        string? name;
        if (_options.ResponseSchemaNames.TryGetValue(method, out string? configured)) name = configured;
        else
        {
            string? reference = parameter?["$ref"]?.GetValue<string>();
            string? parameterName = reference?[(reference.LastIndexOf('/') + 1)..];
            name = parameterName?.EndsWith("Params", StringComparison.Ordinal) == true ? parameterName[..^6] + "Response" : CSharpNames.Identifier(method) + "Response";
            _diagnostics.Add("Inferred " + method + " result as " + name + " by naming convention; ResponseSchemaNames can override this association.");
        }
        if (!definitions.ContainsKey(name))
            throw new ArgumentException("Cannot resolve response schema for '" + method + "' (expected " + name + "). Supply supplementary definitions and/or ResponseSchemaNames. A request is never inferred to be a notification.");
        return name;
    }
}
