using System;
using System.Collections.Generic;

namespace AppKeeper;

internal sealed class PigeonData
{
    public int Protocol { get; set; }
    public PigeonRelayConfig Relay { get; set; } = new();
    public int Port { get; set; } = 48620;
    public string Share { get; set; } = "share";
    public long AutoLimit { get; set; } = 1_000_000_000;
    public List<PigeonPeer> Peers { get; set; } = [];
    public List<PigeonItem> Items { get; set; } = [];
}

internal sealed record PigeonPeer(string Key, string Name, string Address, int Port, string State, bool Auto, bool Pull = false, string? Secret = null);
internal sealed record PigeonRelayConfig(bool Enabled = false, string Host = "", int Port = 48621, string Secret = "", string Pin = "");

internal sealed record PigeonItem(Guid Id, string Peer, bool Outgoing, string Kind, string Value,
    DateTimeOffset At, string State, long Size = 0, string? Path = null, string? Digest = null,
    long Progress = 0, bool Archived = false, DateTime? SourceModified = null, string? OriginalFolder = null, bool Unread = false, string? Envelope = null)
{
    internal string? LocalFile => Kind == "file" && (Outgoing || State == "saved") &&
        Path != null && System.IO.Path.IsPathFullyQualified(Path) ? Path : null;
}

internal sealed record Discovery(string Key, string Name, int Port);
internal sealed record DiscoveredPeer(Discovery Computer, string Address, DateTimeOffset LastSeen);
