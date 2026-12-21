using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Application.Features.Interactions.Update;

public sealed class Scenario(IInteractionPersistence persistence, LocalProfileOperation operation)
{
    public async Task<Interaction> ExecuteAsync(Input request, CancellationToken cancellationToken)
    {
        var ownerId = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        cancellationToken = admission.CancellationToken;
        var participantIds = request.ParticipantIds?.Distinct().ToList() ?? [];

        if (string.IsNullOrWhiteSpace(request.Title) || participantIds.Count == 0)
        {
            throw new FeatureValidationException("Title and at least one participant are required.");
        }

        if (request.OccurredAt == DateTimeOffset.MinValue)
            throw new FeatureValidationException("OccurredAt must be a valid date when supplied.");

        var interaction = await persistence.FindForUpdateAsync(ownerId, request.Id, cancellationToken);

        if (interaction is null)
        {
            throw new NotFoundException();
        }

        var existingParticipantCount = await persistence.CountParticipantsAsync(ownerId, interaction.UserProfileId, participantIds, cancellationToken);

        if (existingParticipantCount != participantIds.Count)
        {
            throw new NotFoundException();
        }

        interaction.Title = request.Title.Trim();
        if (request.Description is not null)
            interaction.Description = request.Description.Trim();
        interaction.UserThoughts = request.UserThoughts;
        if (request.OccurredAt is { } occurredAt)
            interaction.OccurredAt = occurredAt.ToUniversalTime();

        var removedParticipants = interaction.Participants
            .Where(participant => !participantIds.Contains(participant.PersonId))
            .ToList();

        var existingParticipantIds = interaction.Participants
            .Select(participant => participant.PersonId)
            .ToHashSet();
        var addedParticipants = participantIds
            .Where(personId => !existingParticipantIds.Contains(personId))
            .Select(personId => new InteractionParticipant
            {
                InteractionId = interaction.Id,
                PersonId = personId
            })
            .ToList();

        await persistence.UpdateInteractionAsync(interaction, removedParticipants, addedParticipants, cancellationToken);

        return interaction;
    }
}
