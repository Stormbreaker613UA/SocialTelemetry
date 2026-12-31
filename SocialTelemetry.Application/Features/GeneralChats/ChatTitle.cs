using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.GeneralChats;

internal static class ChatTitle
{
    internal static string Normalize(string? title, AnalysisOptions limits)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Contains('\0')) throw new InvalidInputException();
        var normalized = title.Trim();
        if (normalized.Length > limits.InteractionTitleCharacters) throw new InvalidInputException();
        return normalized;
    }
}
