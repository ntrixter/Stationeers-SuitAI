using System;
using System.Collections.Generic;

namespace SuitAI;

/// <summary>What the panel needs from a backend: the local Claude controller, or the relay to the host's.</summary>
public interface ISuitAi : IDisposable
{
    SessionInfo Active { get; }
    IEnumerable<SessionInfo> Sessions { get; }
    bool HasSessions { get; }
    bool Busy { get; }
    string Status { get; }
    string LastModelName { get; }
    int PendingApprovals { get; }
    /// <summary>The open session is an idle temp one: the next message clears it first.</summary>
    bool ActiveStale { get; }
    /// <summary>The next message continues the open session even though it is stale.</summary>
    void ContinueStale();
    UsageWindow FiveHour { get; }
    UsageWindow SevenDay { get; }
    bool AutoApprove { get; set; }
    /// <summary>Non-null when the panel should show a line under the title, e.g. "via host".</summary>
    string Banner { get; }
    event Action ContentChanged;

    void Update();
    void Select(SessionInfo s);
    SessionInfo NewSession();
    void Rename(SessionInfo s, string name);
    void Delete(SessionInfo s);
    /// <summary>Makes a session temp, or keeps it.</summary>
    void SetTemp(SessionInfo s, bool temp);
    void SetModel(string alias);
    void SetEffort(string effort);
    /// <param name="about">One line shown under the message in the chat (ASK: which alert it is about).</param>
    /// <param name="context">Extra text the AI gets and the chat does not show (ASK: the alert's data).</param>
    void Send(string text, string about = null, string context = null);
    void Interrupt();
    void Resolve(ChatEntry entry, bool approve);
}
