using System.Security.Cryptography;
using System.Text;
using JobPilot.Web.Models.Agent;

namespace JobPilot.Web.Services;

internal sealed class AgentConversationState
{
    public List<ChatMessage> Messages { get; } = [];
    public (Guid Id, AgentChatRequest Request)? LastWorkflow { get; set; }
    public (Guid ConversationId, Guid Operation, AgentChatRequest Request)? LastResumeTurn { get; set; }
    public (Guid ConversationId, Guid Operation, CareerChatRequest Request)? LastCareerTurn { get; set; }
    public Guid? ActiveConversationId { get; set; }
    public string? ActiveListingFingerprint { get; private set; }
    public bool CanRetry { get; set; }
    public string? Error { get; set; }

    public void SetCareerContext(Guid? conversationId, string? listingFingerprint)
    {
        ActiveConversationId = conversationId;
        ActiveListingFingerprint = listingFingerprint;
    }

    public Guid SelectCareerConversation(string? listing) =>
        ActiveConversationId is Guid active && (string.IsNullOrWhiteSpace(listing) || Fingerprint(listing) == ActiveListingFingerprint)
            ? active : Guid.NewGuid();

    public void AcceptCareerTurn(Guid conversationId, string? listing)
    {
        var fingerprint = string.IsNullOrWhiteSpace(listing)
            ? conversationId == ActiveConversationId ? ActiveListingFingerprint : null
            : Fingerprint(listing);
        SetCareerContext(conversationId, fingerprint);
    }

    private static string Fingerprint(string listing) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(listing.Trim().ReplaceLineEndings("\n"))));
}
