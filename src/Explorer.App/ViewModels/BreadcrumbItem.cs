namespace Explorer.App.ViewModels;

/// <summary>One clickable segment of the address bar.</summary>
public sealed record BreadcrumbItem(string Label, string Path, bool IsLast);
