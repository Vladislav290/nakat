using System.Reflection;

namespace Nakat.App;

/// <summary>Сведения о программе. Адрес репозитория задаётся один раз, в Directory.Build.props.</summary>
internal static class AppInfo
{
    public static string Version { get; } = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
    public static string Repository { get; } = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "RepositoryUrl")?.Value?.TrimEnd('/') ?? "";
    /// <summary>Имя на GitHub: вторая с конца часть адреса репозитория.</summary>
    public static string Developer { get; } = Repository.Split('/') is { Length: > 3 } parts ? parts[^2] : "";
}
