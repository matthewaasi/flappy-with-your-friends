namespace FlappyServer.Persistence.Entities;

internal sealed class GameReplay
{
    public Guid Id { get; set; }
    public DateTime StartedUtc { get; set; }
    public required string Mode { get; set; }
    public required string Build { get; set; }
    public int Format { get; set; }
    public int TickRate { get; set; }
    public int ChunkFrames { get; set; }
    public double PipeWidth { get; set; }
    public int LastFrame { get; set; }
    public int LastChunk { get; set; } = -1;
    public required string Status { get; set; }
    public int? ForfeitedPlayerId { get; set; }
    public List<ReplayParticipant> Players { get; set; } = [];
}

internal sealed class ReplayParticipant
{
    public Guid ReplayId { get; set; }
    public int PlayerId { get; set; }
    public required string Name { get; set; }
    public string? AccountIdentity { get; set; }
    public string? GuestAddress { get; set; }
    public bool IsNpc { get; set; }
}

internal sealed class ReplayChunk
{
    public Guid ReplayId { get; set; }
    public int Index { get; set; }
    public required byte[] Data { get; set; }
}
