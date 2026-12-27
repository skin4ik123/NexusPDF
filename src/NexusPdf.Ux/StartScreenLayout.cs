namespace NexusPdf.Ux;

/// <summary>
/// Быстрые действия стартового экрана — работа, ради которой документ
/// открывать не нужно: собрать, сравнить, создать, обработать или напечатать
/// сразу много файлов. Раньше до них можно было добраться только через меню,
/// а «Объединить» и «Сравнить» к тому же требовали открытый документ, хотя он
/// им не нужен.
/// </summary>
public static class StartScreenLayout
{
    public static IReadOnlyList<string> Actions { get; } = new[]
    {
        CommandIds.MergePdfs,
        CommandIds.CreateFromImages,
        CommandIds.CompareDocuments,
        CommandIds.Workspace, CommandIds.BatchProcess,
        CommandIds.BatchPrint,
        CommandIds.CommandPalette,
    };
}
