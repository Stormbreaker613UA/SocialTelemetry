using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.AnalyzeInteraction;
using SocialTelemetry.Domain.People;

namespace SocialTelemetry.Application.Features.ProfileSuggestions.Review;

public sealed class Scenario(ISuggestionPersistence persistence, LocalProfileOperation operation)
{
    public Task<ReviewedSuggestion> AcceptAsync(Guid analysisId, Guid suggestionId, string? editedValue,
        CancellationToken cancellationToken) =>
        ReviewAsync(analysisId, suggestionId, SuggestionStatus.Accepted, editedValue, cancellationToken);

    public Task<ReviewedSuggestion> RejectAsync(Guid analysisId, Guid suggestionId, CancellationToken cancellationToken) =>
        ReviewAsync(analysisId, suggestionId, SuggestionStatus.Rejected, null, cancellationToken);

    private async Task<ReviewedSuggestion> ReviewAsync(Guid analysisId, Guid suggestionId, SuggestionStatus decision,
        string? editedValue, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        return await persistence.ReviewAsync(owner, analysisId, suggestionId,
            (suggestion, person) => Apply(suggestion, person, decision, editedValue), admission.CancellationToken);
    }

    private static ReviewedSuggestion Apply(SuggestedProfileUpdate suggestion, Person person,
        SuggestionStatus decision, string? editedValue)
    {
        if (suggestion.Status != SuggestionStatus.Pending) throw new ConflictException();
        if (!AnalysisContract.SuggestedFields.Contains(suggestion.Field, StringComparer.Ordinal))
            throw new InvalidInputException();

        var now = DateTimeOffset.UtcNow;
        string? accepted = null;
        if (decision == SuggestionStatus.Accepted)
        {
            accepted = editedValue ?? suggestion.SuggestedValue;
            // Preserve the analysis contract's text bound and the exact value the user chose.
            if (string.IsNullOrWhiteSpace(accepted) || accepted.Length > 4_000) throw new InvalidInputException();
            switch (suggestion.Field)
            {
                case nameof(Person.Description): person.Description = accepted; break;
                case nameof(Person.HowWeMet): person.HowWeMet = accepted; break;
                case nameof(Person.Notes): person.Notes = accepted; break;
                default: throw new InvalidInputException();
            }
            person.UpdatedAt = now;
        }

        suggestion.AcceptedValue = accepted;
        suggestion.Status = decision;
        suggestion.ReviewedAt = now;
        return new ReviewedSuggestion(suggestion.Id, person.Id, suggestion.InteractionAnalysisId, suggestion.Field,
            suggestion.SuggestedValue, decision, accepted, now);
    }
}
