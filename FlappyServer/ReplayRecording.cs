using System.IO.Compression;
using System.Text.Json;
using FlappyCore;
using FlappyServer.Persistence.Entities;

namespace FlappyServer;

// Owned by the authoritative game loop. The writer receives immutable snapshots
// and handles encoding and persistence off the simulation thread.
internal sealed class ReplayRecording(ReplayStore store, GameReplay replay, int origin)
{
    internal const int Format = 1;
    internal const int ChunkFrames = GameSim.TickRate * 5;

    private List<Protocol.RoundStateMsg> frames = [];
    private int index;
    private bool ended;

    public void Start(Protocol.RoundStateMsg first)
    {
        frames.Add(first);
        store.Start(replay, new Block(0, origin, [first]));
    }

    public void Record(Protocol.RoundStateMsg state)
    {
        if (ended || state.Frame < frames[^1].Frame) return;
        int nextIndex = (state.Frame - origin) / ChunkFrames;
        if (nextIndex > index)
        {
            // Keep both samples around the boundary available to either chunk.
            var previous = frames[^1];
            frames.Add(state);
            store.Save(replay.Id, new Block(index, origin, frames));
            frames = [previous, state];
            index = nextIndex;
        }
        else if (frames[^1].Frame == state.Frame) frames[^1] = state;
        else frames.Add(state);
    }

    public void Finish(string status, int? forfeitedPlayerId = null)
    {
        if (ended) return;
        ended = true;
        store.Save(replay.Id, new Block(index, origin, frames), status, forfeitedPlayerId);
    }

    internal sealed record Block(int Index, int Origin, IReadOnlyList<Protocol.RoundStateMsg> Frames)
    {
        // The boundary sample may belong to the following chunk. Only advertise
        // a frame through its own chunk once that chunk is durable.
        public int LastFrame => Math.Min(Frames[^1].Frame - Origin, (Index + 1) * ChunkFrames - 1);

        public byte[] Encode()
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            using (var json = new Utf8JsonWriter(gzip))
            {
                // V1 stores fixed geometry once per pipe and appearance once per
                // style. Frames contain only the camera distance and changing poses.
                var pipes = new SortedDictionary<int, (double X, double Y, double Gap)>();
                var styles = new Dictionary<(string Skin, int Accessories, bool Admin), int>();
                var impacts = new Dictionary<(int Id, int Frame), Protocol.ImpactState>();
                json.WriteStartObject();
                json.WriteStartArray("frames");
                foreach (var frame in Frames)
                {
                    var course = frame.Course;
                    int firstPipe = course.Spawned - course.Pipes.Length;
                    for (int i = 0; i < course.Pipes.Length; i++)
                    {
                        var pipe = course.Pipes[i];
                        pipes.TryAdd(firstPipe + i, (pipe.X + course.Distance, pipe.GapY, pipe.Gap));
                    }
                    json.WriteStartArray();
                    json.WriteNumberValue(frame.Frame - Origin);
                    json.WriteNumberValue(Math.Round(course.Distance, 2));
                    json.WriteNumberValue(firstPipe);
                    json.WriteNumberValue(course.Pipes.Length);
                    json.WriteNumberValue(frame.Team?.PilotId ?? -1);
                    json.WriteStartArray();
                    foreach (var bird in frame.Players)
                    {
                        // A shared bird keeps the same track ID through pilot handoffs.
                        var style = (bird.Skin, (int)bird.Accessories, bird.Admin);
                        if (!styles.TryGetValue(style, out int styleIndex)) styles.Add(style, styleIndex = styles.Count);
                        if (bird.Impact is { } impact && bird.DeathFrame is { } death)
                            impacts.TryAdd((bird.PlayerId, death - Origin), impact);
                        json.WriteStartArray();
                        json.WriteNumberValue(bird.PlayerId);
                        json.WriteNumberValue(Math.Round(bird.X - course.Distance, 2));
                        json.WriteNumberValue(Math.Round(bird.Y, 2));
                        json.WriteNumberValue(Math.Round(bird.Angle, 3));
                        json.WriteNumberValue(bird.Score);
                        json.WriteNumberValue(bird.DeathFrame is { } deadAt ? deadAt - Origin : -1);
                        json.WriteNumberValue(bird.FlapFrame is { } flapAt && flapAt >= Origin ? flapAt - Origin : -1);
                        json.WriteNumberValue(styleIndex);
                        json.WriteEndArray();
                    }
                    json.WriteEndArray();
                    json.WriteEndArray();
                }
                json.WriteEndArray();
                json.WriteStartObject("pipes");
                foreach (var (id, pipe) in pipes)
                {
                    json.WriteStartArray(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    json.WriteNumberValue(Math.Round(pipe.X, 2));
                    json.WriteNumberValue(Math.Round(pipe.Y, 2));
                    json.WriteNumberValue(Math.Round(pipe.Gap, 2));
                    json.WriteEndArray();
                }
                json.WriteEndObject();
                json.WriteStartArray("styles");
                foreach (var style in styles.OrderBy(pair => pair.Value).Select(pair => pair.Key))
                {
                    json.WriteStartArray();
                    json.WriteStringValue(style.Skin);
                    json.WriteNumberValue(style.Accessories);
                    json.WriteBooleanValue(style.Admin);
                    json.WriteEndArray();
                }
                json.WriteEndArray();
                json.WriteStartArray("impacts");
                foreach (var (key, impact) in impacts)
                {
                    json.WriteStartObject();
                    json.WriteNumber("playerId", key.Id);
                    json.WriteNumber("frame", key.Frame);
                    json.WritePropertyName("impact");
                    JsonSerializer.Serialize(json, impact, Protocol.Json);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            return buffer.ToArray();
        }
    }
}
