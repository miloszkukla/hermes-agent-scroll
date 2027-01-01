namespace Hermes.Application;

/// <summary>Bytes completed in the current local staging or integrity check phase.</summary>
public sealed record ModelStageProgress(string Phase, long CompletedBytes, long TotalBytes);
