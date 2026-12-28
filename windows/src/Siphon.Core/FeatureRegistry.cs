using System.Reflection;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 自动发现所有 IFeatureService 实现，供 CLI 与本地 REST API 统一调用。
/// 新功能只需实现接口并保持无参构造函数，不需要在这里手工登记。
/// </summary>
public static class FeatureRegistry
{
    private static readonly Lazy<IReadOnlyList<IFeatureService>> LazyAll =
        new(Discover, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<IFeatureService> All => LazyAll.Value;

    public static IFeatureService? Find(string name)
        => All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    public static async Task<JsonObject> InvokeAsync(string name, JsonObject args,
        CancellationToken cancellationToken = default)
    {
        var service = Find(name);
        if (service is null)
        {
            return FeatureResult.Fail(L10n.T("未知功能：{0}（可用：{1}）", name, string.Join(", ", All.Select(s => s.Name))),
                "unknown_feature");
        }

        try
        {
            return await service.InvokeAsync(args, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    private static IReadOnlyList<IFeatureService> Discover()
    {
        var list = new List<IFeatureService>();
        foreach (var type in typeof(FeatureRegistry).Assembly.GetTypes()
                     .Where(t => t.IsClass && !t.IsAbstract && typeof(IFeatureService).IsAssignableFrom(t))
                     .OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (type.GetConstructor(Type.EmptyTypes) is null)
            {
                continue;
            }

            try
            {
                if (Activator.CreateInstance(type) is IFeatureService service)
                {
                    list.Add(service);
                }
            }
            catch (TargetInvocationException)
            {
                // 构造失败的插件不应让整个注册表不可用。
            }
        }

        return list.AsReadOnly();
    }
}
