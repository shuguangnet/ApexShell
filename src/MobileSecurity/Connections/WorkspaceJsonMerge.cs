// src/MobileSecurity/Connections/WorkspaceJsonMerge.cs（新增）
using System.Text.Json.Nodes;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 「已知字段以新值为准，未知字段从原文保留」的 JSON 合并。
/// <para>
/// 元素级匹配键：<c>groups/deletedGroups/servers/deletedServers</c> 用 <c>id</c>；
/// <c>vlessNodes</c> 没有 id，用 <c>(route 的规范化 JSON, name)</c>；<c>deletedAt</c> 用属性名。
/// 这是一条纯函数（无 IO），§4.4 直接对它做表驱动测试。
/// </para>
/// </summary>
public static class WorkspaceJsonMerge
{
    private static readonly Dictionary<string, string[]> Known = new(StringComparer.Ordinal)
    {
        ["$"] = ["groups", "servers", "deletedServers", "deletedGroups", "deletedAt", "vlessNodes"],
        ["group"] = ["id", "name", "parentId", "importId"],
        ["server"] =
        [
            "id", "name", "host", "port", "username", "groupId", "authentication", "keyPath", "encoding",
            "importId", "importNote", "requiresProxy", "protocol", "route", "forwards", "managedKeyId",
            "notes", "enableExecChannel", "rdpDisplay",
        ],
        ["route"] = ["kind", "host", "port", "user", "jumpId", "protectedNode"],
        ["forward"] = ["remote", "port", "destination", "destinationPort"],
        ["display"] = ["width", "height", "fullScreen"],
        ["vlessNode"] = ["name", "route", "notes"],
    };

    private static readonly Dictionary<string, string> ArrayKinds = new(StringComparer.Ordinal)
    {
        ["groups"] = "group",
        ["deletedGroups"] = "group",
        ["servers"] = "server",
        ["deletedServers"] = "server",
        ["vlessNodes"] = "vlessNode",
        ["forwards"] = "forward",
    };

    public static UnknownFieldAudit Audit(JsonObject document)
    {
        var fields = new List<string>();
        VisitObject(document, "$", string.Empty, fields);
        return fields.Count == 0 ? UnknownFieldAudit.Clean : new UnknownFieldAudit(fields.ToArray());

        void VisitObject(JsonObject node, string kind, string path, List<string> sink)
        {
            if (!Known.TryGetValue(kind, out var allowed)) return;
            foreach (var (name, value) in node)
            {
                if (!allowed.Contains(name, StringComparer.Ordinal))
                    sink.Add($"{path}{(path.Length == 0 ? string.Empty : ".")}{name}");
                Visit(value, name, path.Length == 0 ? name : $"{path}.{name}", sink);
            }
        }

        void Visit(JsonNode? node, string property, string path, List<string> sink)
        {
            if (node is JsonObject obj)
            {
                // 集合的子元素有自己的 kind（servers[] → server）。
                if (ArrayKinds.TryGetValue(property, out var kind)) VisitObject(obj, kind, path, sink);
                else if (property == "route") VisitObject(obj, "route", path, sink);
                else if (property == "rdpDisplay") VisitObject(obj, "display", path, sink);
                else if (property == "deletedAt") { /* 字典型，键即 id，不审计 */ }
                else VisitObject(obj, property, path, sink);
            }
            else if (node is JsonArray array)
            {
                for (int i = 0; i < array.Count; i++)
                    Visit(array[i], ArrayKinds.GetValueOrDefault(property, property), $"{path}[{i}]", sink);
            }
        }
    }

    /// <summary>把 <paramref name="original"/> 中「<paramref name="updated"/> 没有的未知属性」补回去。</summary>
    public static JsonObject Merge(JsonObject original, JsonObject updated)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(updated);
        MergeObject(original, updated, "$");
        return updated;

        void MergeObject(JsonObject source, JsonObject target, string kind)
        {
            if (!Known.TryGetValue(kind, out var allowed)) return;
            foreach (var (name, value) in source)
            {
                if (target.TryGetPropertyValue(name, out var existing))
                {
                    MergeValue(value, existing, ArrayKinds.GetValueOrDefault(name, name));
                    continue;
                }
                if (!allowed.Contains(name, StringComparer.Ordinal)) target[name] = value?.DeepClone();
            }
        }

        void MergeValue(JsonNode? source, JsonNode? target, string kind)
        {
            if (source is JsonObject sourceObject && target is JsonObject targetObject)
            {
                if (kind == "route") MergeObject(sourceObject, targetObject, "route");
                else if (kind == "display") MergeObject(sourceObject, targetObject, "display");
                else if (kind is "group" or "server" or "vlessNode") MergeObject(sourceObject, targetObject, kind);
                else MergeObject(sourceObject, targetObject, kind);
                // 嵌套的 route/rdpDisplay 也要递归（server 对象里的 route 属性）
                foreach (var (name, child) in targetObject)
                {
                    if (name == "route") MergeValue(sourceObject[name], child, "route");
                    else if (name == "rdpDisplay") MergeValue(sourceObject[name], child, "display");
                }
                return;
            }

            if (source is JsonArray sourceArray && target is JsonArray targetArray)
            {
                var key = ArrayKinds.GetValueOrDefault(kind, kind);
                var lookup = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var item in sourceArray)
                {
                    if (ElementKey(item, key) is { } elementKey) lookup[elementKey] = item;
                }
                foreach (var item in targetArray)
                {
                    if (ElementKey(item, key) is not { } elementKey || !lookup.TryGetValue(elementKey, out var previous)) continue;
                    MergeValue(previous, item, key);
                }
            }
        }

        static string? ElementKey(JsonNode? node, string kind) => node switch
        {
            JsonObject obj when obj["id"] is JsonValue id => "id:" + id.ToJsonString(),
            JsonObject obj when kind == "vlessNode" =>
                "node:" + (obj["name"]?.ToJsonString() ?? "") + "\n" + (obj["route"]?.ToJsonString() ?? ""),
            JsonObject obj when kind == "forward" =>
                "fwd:" + (obj["remote"]?.ToJsonString() ?? "") + ":" + (obj["port"]?.ToJsonString() ?? ""),
            _ => null,
        };
    }
}
