using Meitou.Data.World;
using System.Numerics;
using System.Security.Cryptography;
using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Bodies;

namespace Meitou.Networking.VNext;
public readonly record struct GamePresentationSource(ulong Publication, ulong Tick, ulong PacketSequence = 0, uint Revision = 0, bool Checkpoint = false);
public enum GameDepartureReason
{
    OutOfScope,
    Destroyed
}

public readonly record struct GameEntityDeparture(ulong Entity, uint InterestGeneration, GameDepartureReason Reason);
public sealed record GameMotionCapture(MotionRecord Record, MotionRelevance Relevance);
public sealed record GameStateMotionPublication(IReadOnlyList<GameMotionCapture> Motion, IReadOnlyList<(ulong Entity, uint Generation)> WithdrawnMotion);
/// <summary>Attribution for an encoded component record with a single known world zone.</summary>
public readonly record struct GameComponentZone(ushort Field, ZoneCoordinate Zone);
public sealed record GameStatePublication(ulong Sequence, bool Baseline, IReadOnlyList<byte[]> Frames)
{
    /// <summary>Largest single entity record before compression. Never serialized on the wire.</summary>
    public (ulong Entity, ushort Field, int Bytes) LargestRecord { get; init; }
    public IReadOnlyDictionary<ushort, long> ComponentBytes { get; init; } = new Dictionary<ushort, long>();
    /// <summary>Optional spatial subset of ComponentBytes for server-side diagnostics.</summary>
    public IReadOnlyDictionary<GameComponentZone, long>? ComponentZoneBytes { get; init; }
    public bool RequiresBulk => Baseline || MoreTerrain || Frames.Sum(f => (long)f.Length) > 64 * 1024;

    /// <summary>
    /// Deliver a small inventory update atomically on the ordered lifecycle lane, after its entity declarations.
    /// A single frame cannot interleave staging with a bulk commit. Large updates retain the normal bulk flow control.
    /// </summary>
    public bool ImmediateInventory => !Baseline && !MoreTerrain && Frames.Count == 1 && InventoryChanged(ComponentBytes);

    /// <summary>
    /// Trade, loot, held item, barter, open container, and character inventory fields in GameComponentSchema.
    /// </summary>
    internal static bool InventoryChanged(IReadOnlyDictionary<ushort, long> fields) =>
        fields.Keys.Any(id => id is 1025 or >= 1029 and <= 1034 or 1055 or >= 1080 and <= 1082 or 2071);
    /// <summary>
    /// A subsequent bulk transfer will finish this publication's terrain before the view can be acknowledged.
    /// </summary>
    public bool MoreTerrain { get; init; }
    public IReadOnlyList<GameMotionCapture> Motion { get; init; } = [];
    public IReadOnlyList<(ulong Entity, uint Generation)> WithdrawnMotion { get; init; } = [];
}

/// <summary>Recipient-only, detached per-field publication. Reliable frames must be retained by the transport until delivered.
/// Field IDs and typed delegates are static; capture never reflects or encodes a whole view/character.</summary>
public sealed partial class GameStatePublisher(WorldViewCodec codec, Func<CharacterId, ulong> entityOf, ulong sessionEpoch, ulong viewEpoch,
    TimeProvider? timeProvider = null)
{
    /// <summary>
    /// Large changing tooltip tables publish at most twice per second; static explanatory text never slows dynamic bar updates.
    /// </summary>
    const int LargeMeterTooltipBytes = 1024;

    /// <summary>
    /// The maximum coalescing delay for a changing large meter presentation, independent of simulation pause and time scale.
    /// </summary>
    static readonly TimeSpan LargeMeterTooltipInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// A monotonic clock, optionally supplied by a host that needs deterministic presentation scheduling.
    /// </summary>
    readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Terrain and map patch batches use the same authority capture and authorization as the first bulk transfer.
    /// </summary>
    readonly TerrainPatchPublication _terrain = new();
    readonly MapPatchPublication _maps = new();

    /// <summary>
    /// The publication clock and recipient for terrain continuations.
    /// </summary>
    PlayerWorldView? _terrainSource;

    /// <summary>
    /// Authority-owner copies of this recipient's observed ragdolls, independent of the worker's publication baseline.
    /// </summary>
    readonly RagdollPoseCapture _ragdollCapture = new();

    readonly AnimationDescriptorCatalog _animationDescriptors = new();
    readonly HashSet<ushort> _bulkAnimationDescriptors = [];
    readonly HashSet<ushort> _criticalAnimationDescriptors = [];
    readonly Dictionary<(ulong Entity, ushort Field), byte[]> _previous = new();
    readonly Dictionary<(ulong Entity, ushort Field), object?> _previousObjects = new();

    /// <summary>
    /// Only complete panels establish a basis. Ordered lifecycle updates can precede a bulk transfer without being acknowledged.
    /// </summary>
    readonly Dictionary<(ulong Entity, ushort Field), (byte[] Data, bool Lifecycle)> _panels = [];
    readonly Dictionary<ulong, (CharacterId Id, uint Generation)> _entities = new();
    readonly Dictionary<ulong, uint> _generations = new();
    readonly HashSet<ulong> _motionRetired = new();
    RecipientCaptureIdentity? _identity;
    ulong _sequence;
    readonly Dictionary<ulong, (MotionRecord Record, long Tick)> _motion = new();
    /// <summary>
    /// Per-recipient index of authorized observers, including carrier positions for carried roles.
    /// </summary>
    readonly SpatialGrid _observers = new(World.PlayerNearRadius);
    internal sealed record TrackedAnimation(AnimationPlaybackState State, ushort[] Descriptors, byte[] Bytes);
    sealed record TrackedHealthParts(HealthPartView[] Parts, float? KoPoint);
    sealed record TrackedBounties(double BaseGameHours, BountyLine[]? Values);
    sealed record TrackedPrison(double BaseGameHours, PrisonView Value);

    /// <summary>
    /// Detached immutable effect metadata and its precomputed digest; ticking durations do not hash or encode long descriptions again.
    /// </summary>
    sealed record TrackedEffectDefinitions(IReadOnlyList<StatusEffectView> Values, IReadOnlyDictionary<string, int> Indices, byte[] Digest);

    /// <summary>
    /// Last sent tooltip metadata and timestamp. Existing component-cache lifecycle removal also removes this pacing state.
    /// </summary>
    sealed record TrackedMeterTooltips(MeterReading?[] Values, long SentAt);

    /// <summary>Call on the authority owner before handing the immutable recipient projection to the encoding worker.
    /// PublishCharacters/world publication own their value collections; the mutable appearance, pose and turret buffers are copied here.</summary>
    public static string ComponentName(ushort id) => id switch
    {
        0 => "EntityLifecycle",
        3000 => "InitialMotion",
        3001 => "DrawYaw",
        3002 => "AnimationPlayback",
        3003 => "AnimationDescriptors",
        GameComponentSchema.MeterTooltipsField or GameComponentSchema.EffectDefinitionsField or GameComponentSchema.AppearanceTintsField
            => GameComponentSchema.AuxiliaryCharacterFields[id],
        _ => GameComponentSchema.ViewFields.FirstOrDefault(f => f.Id == id)?.Name ?? GameComponentSchema.SnapshotFields.FirstOrDefault(f => f.Id == id)?.Name ?? GameComponentSchema.CharacterFields.FirstOrDefault(f => f.Id == id)?.Name ?? throw new ArgumentOutOfRangeException(nameof(id)),
    };
    public PlayerWorldView DetachForEncoding(PlayerWorldView view) => _ragdollCapture.Detach(codec, view);
    public GameStatePublication Capture(PlayerWorldView view, IReadOnlyDictionary<ulong, AnimationPlaybackState>? animations = null, IReadOnlySet<ulong>? destroyedEntities = null) =>
        Capture(view, animations, destroyedEntities, measureZones: false);

    /// <summary>Encodes the normal publication with optional diagnostic attribution for spatial records.</summary>
    public GameStatePublication Capture(PlayerWorldView view, IReadOnlyDictionary<ulong, AnimationPlaybackState>? animations,
        IReadOnlySet<ulong>? destroyedEntities, bool measureZones)
    {
        if (_terrain.Pending || _maps.Pending) throw new InvalidOperationException("Finish the terrain publication before taking another bulk capture.");
        WorldViewCodec.Validate(view);
        view = ItemTagProjection.Capture(view);
        if (view.Snapshot.Characters.Count > 4096)
            throw new InvalidDataException("Recipient entity subscription exceeds protocol bound.");
        var source = new RecipientCaptureIdentity(view.World, view.Player, view.ConnectionGeneration);
        if (_identity is { } old && old != source)
            throw new InvalidDataException("Publisher recipient changed.");
        _identity = source;
        if (sessionEpoch == 0 || viewEpoch == 0 || _sequence == ulong.MaxValue)
            throw new InvalidDataException("Invalid publication epoch.");
        ulong revision = ++_sequence;
        bool baseline = revision == 1;
        using var stream = new BoundedBuffer(GameStateWire.MaximumBytes);
        using var writer = new BinaryWriter(stream);
        WritePublicationClock(writer, view);
        var current = new HashSet<ulong>();
        _observers.Build(view.ObservationAnchors);
        var captures = new List<GameMotionCapture>();
        var withdrawals = new List<(ulong Entity, uint Generation)>();
        long capturedBytes = stream.Length + sizeof(int);
        var records = new List<PublicationRecord>();
        ZoneCoordinate? characterZone = null;
        void ReserveCaptured(long bytes)
        {
            capturedBytes += bytes;
            if (capturedBytes > GameStateWire.MaximumBytes)
                throw new InvalidDataException("Captured recipient components exceed bulk bound.");
        }
        void Add(ulong entity, uint generation, ushort field, byte[] data, object? tracked = null, bool trackObject = false)
        {
            ReserveCaptured(GameComponentSchema.ExpandedSize(field, data) + 19L);
            var key = (entity, field);
            if (!_previous.TryGetValue(key, out var prior) || (!ReferenceEquals(prior, data) && !prior.AsSpan().SequenceEqual(data)))
            {
                records.Add(new(2, entity, generation, field, data, characterZone));
                _previous[key] = data;
                if (trackObject)
                    _previousObjects[key] = tracked;
            }
            else if (trackObject && !_previousObjects.ContainsKey(key))
            {
                _previousObjects[key] = tracked;
            }
        }

        foreach (var f in GameComponentSchema.ViewFields.Where(f => !GameCollectionSchema.Ids.Contains(f.Id) && (baseline || f.Id != 7)))
            Add(0, 0, f.Id, f.Encode(codec, view));
        foreach (var f in GameComponentSchema.SnapshotFields.Where(f => !GameCollectionSchema.Ids.Contains(f.Id)))
        {
            // Registered labels are immutable for the session; reuse their encoded bytes without altering publication cadence.
            bool staticLabels = f.Id == 1062;
            byte[] bytes = staticLabels && view.Snapshot.ModJobNames is System.Collections.Frozen.FrozenDictionary<int, string>
                && _previousObjects.TryGetValue((0, f.Id), out var prior)
                && ReferenceEquals(prior, view.Snapshot.ModJobNames) && _previous.TryGetValue((0, f.Id), out var cached)
                ? cached : f.Encode(codec, view.Snapshot);
            Add(0, 0, f.Id, bytes, staticLabels ? view.Snapshot.ModJobNames : null, staticLabels);
        }
        ReserveCaptured(CaptureCollections(view, (kind, field, value, zone) => records.Add(new(kind, 0, 0, field, value, zone)), measureZones));
        foreach (var c in view.Snapshot.Characters)
        {
            if (measureZones) characterZone = WorldLayout.ZoneOf(c.Position.X, c.Position.Z);
            ulong entity = entityOf(c.Id);
            if (entity == 0 || !current.Add(entity))
                throw new InvalidDataException("Missing or duplicate character entity.");
            bool spawn = !_entities.TryGetValue(entity, out var existing) || existing.Id != c.Id || _motionRetired.Contains(entity);
            uint generation = spawn ? checked(_generations.GetValueOrDefault(entity) + 1) : existing.Generation;
            if (spawn)
            {
                if (!_generations.ContainsKey(entity) && _generations.Count >= 4096)
                    throw new InvalidDataException("Interest fence capacity requires a new view.");
                _generations[entity] = generation;
                _entities[entity] = (c.Id, generation);
                _motionRetired.Remove(entity);
                if (generation > 1) ForgetCharacter(entity);
            }

            captures.Add(CaptureRoot(view, c, entity, generation, spawn));
            // Identity is reliable lifecycle data, emitted only for a new interest generation.
            if (spawn)
            {
                byte[] identity = codec.EncodeComponent(c.Id);
                ReserveCaptured(identity.Length + 19L);
                records.Add(new(1, entity, generation, 0, identity, characterZone));
            }
            CaptureEffectDefinitions(entity, c, out byte[] definitionBytes, out var definitionState);
            Add(entity, generation, GameComponentSchema.EffectDefinitionsField, definitionBytes, definitionState, true);
            var meters = CaptureMeterPresentation(entity, c.Meters, out byte[] tooltipBytes, out object tooltipState);
            Add(entity, generation, GameComponentSchema.MeterTooltipsField, tooltipBytes, tooltipState, true);
            Add(entity, generation, GameComponentSchema.AppearanceTintsField, CharacterTintsCodec.Encode(c.Appearance?.Tints ?? []));
            var presentation = ReferenceEquals(meters, c.Meters) ? c : c with { Meters = meters };
            foreach (var f in GameComponentSchema.CharacterFields)
            {
                EncodeCharacterField(f, entity, presentation, view, spawn, out byte[] fieldBytes, out object? tracked, out bool trackObject);
                Add(entity, generation, f.Id, fieldBytes, tracked, trackObject);
            }

            // Initial roots are reliable; ongoing roots arrive through MotionDatagramCodec/checkpoints.
            if (spawn)
            {
                using var roots = new MemoryStream();
                using var rw = new BinaryWriter(roots);
                rw.Write(c.Position.X);
                rw.Write(c.Position.Y);
                rw.Write(c.Position.Z);
                rw.Write(c.Yaw);
                Add(entity, generation, 3000, roots.ToArray());
            }

            // Draw facing is distinct from navigation yaw and may be NaN. Preserve its exact bit pattern.
            if (spawn)
                Add(entity, generation, 3001, BitConverter.GetBytes(c.DrawYaw));
            if (animations?.TryGetValue(entity, out var animation) == true)
            {
                byte[] dynamicState;
                ushort[] distinctUsed;
                if (_previousObjects.TryGetValue((entity, 3002), out var cachedAnim) && cachedAnim is TrackedAnimation prevAnim && ReferenceEquals(prevAnim.State, animation))
                {
                    dynamicState = prevAnim.Bytes;
                    distinctUsed = prevAnim.Descriptors;
                }
                else
                {
                    dynamicState = CompactAnimationPlaybackCodec.Encode(animation, _animationDescriptors, out var used);
                    distinctUsed = used.Distinct().ToArray();
                    _previousObjects[(entity, 3002)] = new TrackedAnimation(animation, distinctUsed, dynamicState);
                }

                foreach (ushort descriptor in distinctUsed)
                    if (_bulkAnimationDescriptors.Add(descriptor))
                    {
                        byte[] definition = _animationDescriptors.EncodeDefinition(descriptor);
                        ReserveCaptured(definition.Length + 19L);
                        records.Add(new(9, 0, 0, 3003, definition));
                    }
                Add(entity, generation, 3002, dynamicState);
            }
            else if (c.Animations.Count != 0)
                throw new InvalidDataException("Authority animation timeline required for animated character.");
        }

        foreach (var gone in _entities.Keys.Where(e => !current.Contains(e)).ToArray())
        {
            ReserveCaptured(19);
            records.Add(new((byte)(destroyedEntities?.Contains(gone) == true ? 4 : 3), gone, _entities[gone].Generation, 0, [],
                measureZones && _motion.TryGetValue(gone, out var oldMotion) ? WorldLayout.ZoneOf(oldMotion.Record.Position.X, oldMotion.Record.Position.Z) : null));
            withdrawals.Add((gone, _entities[gone].Generation));
            _motion.Remove(gone);
            _entities.Remove(gone);
            _motionRetired.Remove(gone);
            ForgetCharacter(gone);
        }

        byte[]? emptyTerrain = baseline ? TerrainPatchPublication.Manifest([]) : null;
        byte[]? emptyMaps = baseline ? MapPatchPublication.Manifest([]) : null;
        long terrainPlaceholder = (emptyTerrain is null ? 0 : emptyTerrain.Length + 19L)
            + (emptyMaps is null ? 0 : emptyMaps.Length + 19L);
        ReserveCaptured(terrainPlaceholder);
        long wireBytes = stream.Length + sizeof(int) + terrainPlaceholder + records.Sum(record => 19L + record.Data.Length);
        long terrainBudget = Math.Min(GameStateWire.MaximumBytes - capturedBytes, GameStateWire.MaximumBulkPayloadBytes - wireBytes);
        _terrain.Begin(view.Snapshot.TerrainPatches);
        _terrain.Append(terrainBudget, _timeProvider, (kind, field, value, patch) =>
        {
            records.Add(new(kind, 0, 0, field, value, PatchZone(patch, WorldLayout.SampleSpacing, measureZones)));
            terrainBudget -= 19L + value.Length;
        });
        _maps.Begin(view.Snapshot.MapPatches);
        if (!_terrain.Pending && terrainBudget > 0)
            _maps.Append(terrainBudget, _timeProvider, (kind, field, value, patch) =>
                records.Add(new(kind, 0, 0, field, value, MapZone(patch, measureZones))));
        if (_terrain.Pending || _maps.Pending)
        {
            _terrainSource = view;
            if (_terrain.Pending && emptyTerrain is not null) records.Add(new(6, 0, 0, TerrainPatchPublication.Field, emptyTerrain));
            if (_maps.Pending && emptyMaps is not null) records.Add(new(6, 0, 0, MapPatchPublication.Field, emptyMaps));
        }

        return EncodePublication(revision, baseline, stream, writer, records.OrderBy(record => record.Kind == 9 ? 0 : 1).ToList(), measureZones) with
        {
            Motion = captures.AsReadOnly(),
            WithdrawnMotion = withdrawals.AsReadOnly(),
        };
    }

    /// <summary>
    /// Encodes the next terrain batch from the same authority capture. Call while the last bulk publication reports more terrain.
    /// </summary>
    public GameStatePublication ContinueTerrain() => ContinueTerrain(measureZones: false);

    /// <summary>Continues a terrain or map publication with optional spatial diagnostic accounting.</summary>
    public GameStatePublication ContinueTerrain(bool measureZones)
    {
        var view = _terrainSource ?? throw new InvalidOperationException("There is no terrain publication to continue.");
        ulong revision = checked(++_sequence);
        using var stream = new BoundedBuffer(GameStateWire.MaximumBytes);
        using var writer = new BinaryWriter(stream);
        WritePublicationClock(writer, view);
        var records = new List<PublicationRecord>();
        long budget = GameStateWire.MaximumBulkPayloadBytes - stream.Length - sizeof(int);
        if (_terrain.Pending)
        {
            _terrain.Append(budget, _timeProvider, (kind, field, value, patch) =>
            {
                records.Add(new(kind, 0, 0, field, value, PatchZone(patch, WorldLayout.SampleSpacing, measureZones)));
                budget -= 19L + value.Length;
            });
        }
        if (!_terrain.Pending && _maps.Pending && budget > 0)
            _maps.Append(budget, _timeProvider, (kind, field, value, patch) =>
                records.Add(new(kind, 0, 0, field, value, MapZone(patch, measureZones))));
        if (!_terrain.Pending && !_maps.Pending) _terrainSource = null;
        return EncodePublication(revision, false, stream, writer, records, measureZones);
    }

    /// <summary>
    /// Discard this generation's schema keys without scanning other characters.
    /// </summary>
    void ForgetCharacter(ulong entity)
    {
        foreach (var field in GameComponentSchema.CharacterFields) Remove(field.Id);
        foreach (ushort field in GameComponentSchema.AuxiliaryCharacterFields.Keys) Remove(field);
        Remove(3000);
        Remove(3001);
        Remove(3002);

        void Remove(ushort field)
        {
            _previous.Remove((entity, field));
            _previousObjects.Remove((entity, field));
            if (DetailPatch.Supports(field)) _panels.Remove((entity, field));
        }
    }

    /// <summary>
    /// A previous bulk has passed ViewReady. A lifecycle basis can only be referenced on the same ordered lane.
    /// If the candidate spills to bulk, restore those records to their complete values before sending.
    /// </summary>
    GameStatePublication EncodePublication(ulong revision, bool baseline, BoundedBuffer stream, BinaryWriter writer,
        List<PublicationRecord> records, bool measureZones)
    {
        long start = stream.Position;
        List<int>? panels = null, ordered = null;
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (record.Kind != 2 || !DetailPatch.Supports(record.Field)) continue;
            (panels ??= []).Add(i);
            if (!_panels.TryGetValue((record.Entity, record.Field), out var basis)) continue;
            byte[] value = DetailPatch.Encode(basis.Data, record.Data);
            if (ReferenceEquals(value, record.Data)) continue;
            records[i] = record with { Data = value };
            if (basis.Lifecycle) (ordered ??= []).Add(i);
        }

        var result = WriteFrames(revision, baseline, stream, writer, records, measureZones);
        if (panels is null) return result;
        if (ordered is not null && !result.ImmediateInventory)
        {
            foreach (int index in ordered)
            {
                var record = records[index];
                records[index] = record with { Data = _previous[(record.Entity, record.Field)] };
            }
            stream.SetLength(start);
            result = WriteFrames(revision, baseline, stream, writer, records, measureZones);
        }

        foreach (int index in panels)
        {
            var record = records[index];
            var key = (record.Entity, record.Field);
            if (record.Data[0] == 2) continue;
            if (DetailPatch.CanAnchor(record.Data)) _panels[key] = (record.Data, result.ImmediateInventory);
            else _panels.Remove(key);
        }
        return result;
    }

    /// <summary>
    /// Serializes one bounded set of records into the bulk publication's frames.
    /// </summary>
    GameStatePublication WriteFrames(ulong revision, bool baseline, BoundedBuffer stream, BinaryWriter writer,
        List<PublicationRecord> records, bool measureZones)
    {
        var totals = new Dictionary<ushort, long>();
        var zoned = measureZones ? new Dictionary<GameComponentZone, long>() : null;
        (ulong Entity, ushort Field, int Bytes) largest = default;
        writer.Write(records.Count);
        foreach (var r in records)
        {
            writer.Write(r.Kind);
            writer.Write(r.Entity);
            writer.Write(r.Generation);
            writer.Write(r.Field);
            WriteValue(writer, r.Data);
            if (measureZones && r.Entity != 0 && r.Data.Length + 19 > largest.Bytes)
                largest = (r.Entity, r.Field, r.Data.Length + 19);
            CountComponent(totals, zoned, r.Field, r.Data.Length, r.Zone);
        }

        if (stream.Length > GameStateWire.MaximumBytes)
            throw new InvalidDataException("Game publication exceeds bulk bound.");
        bool compact = !baseline && stream.Length is > GameStateWire.FrameBytes - GameStateWire.HeaderBytes and <= 64 * 1024
            && GameStatePublication.InventoryChanged(totals);
        return new(revision, baseline, GameStateWire.Split(sessionEpoch, viewEpoch, revision, baseline, stream.ToArray(), compact))
        {
            MoreTerrain = _terrain.Pending || _maps.Pending,
            ComponentBytes = totals,
            LargestRecord = largest,
            ComponentZoneBytes = zoned,
        };
    }

    /// <summary>One serialized record. The diagnostic zone never enters the wire representation.</summary>
    readonly record struct PublicationRecord(byte Kind, ulong Entity, uint Generation, ushort Field, byte[] Data, ZoneCoordinate? Zone = null);

    /// <summary>Counts the record envelope and encoded payload exactly once.</summary>
    static void CountComponent(Dictionary<ushort, long> totals, Dictionary<GameComponentZone, long>? zoned,
        ushort field, int payloadLength, ZoneCoordinate? zone)
    {
        long bytes = 19L + payloadLength;
        totals[field] = totals.GetValueOrDefault(field) + bytes;
        if (zoned is null || zone is not { } location) return;

        var key = new GameComponentZone(field, location);
        zoned[key] = zoned.GetValueOrDefault(key) + bytes;
    }

    /// <summary>Attributes a patch only when all of its samples lie in one zone.</summary>
    static ZoneCoordinate? PatchZone(GridPatch? patch, double spacing, bool measureZones)
    {
        if (!measureZones || patch is null) return null;

        double origin = WorldLayout.HalfWorldSize;
        var first = WorldLayout.ZoneOf(patch.Column0 * spacing - origin, patch.Row0 * spacing - origin);
        var last = WorldLayout.ZoneOf((patch.Column1 - 1) * spacing - origin, (patch.Row1 - 1) * spacing - origin);
        return first == last ? first : null;
    }

    /// <summary>Uses the correct sampling grid for each map kind.</summary>
    static ZoneCoordinate? MapZone(MapPatch? patch, bool measureZones) =>
        measureZones && patch is not null ? PatchZone(patch, MapPatch.SampleSize(patch.Kind), measureZones) : null;

    void EncodeCharacterField(GameComponentSchema.Field<CharacterSnapshot> f, ulong entity, CharacterSnapshot c, PlayerWorldView view, bool spawn, out byte[] data, out object? tracked, out bool trackObject)
    {
        var key = (entity, f.Id);
        bool hasPrior = !spawn && _previous.TryGetValue(key, out var oldBytes) && _previousObjects.TryGetValue(key, out var oldObj);
        byte[]? priorBytes = hasPrior ? _previous[key] : null;
        object? priorObj = hasPrior ? _previousObjects[key] : null;
        switch (f.Id)
        {
            case 2006:
                trackObject = true;
                if (hasPrior && ((priorObj is null && c.Build is null) || (priorObj is BodyBuild oldBuild && c.Build is { } curBuild && GameComponentEquivalence.SameBuild(oldBuild, curBuild))))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = BodyBuildCodec.Encode(c.Build);
                tracked = c.Build;
                return;
            case 2038:
                trackObject = true;
                if (hasPrior && RagdollPoseCodec.Same(priorObj as BonePose, c.Ragdoll))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                var pose = RagdollPoseCodec.Copy(c.Ragdoll);
                data = RagdollPoseCodec.Encode(pose);
                tracked = pose;
                return;
            case 2039:
                trackObject = true;
                bool detailed = c.IsPlayer || c.Selected || c.Inspected;
                if (hasPrior && ((priorObj is null && c.Body is null) || (priorObj is BodyStatus oldBody && c.Body is { } curBody && GameComponentEquivalence.SameBody(oldBody, curBody, detailed))))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = BodyStatusCodec.Encode(c.Body);
                tracked = c.Body;
                return;
            case 2040:
                trackObject = true;
                float? curKo = c.Hud?.KoPoint ?? c.Hud?.Extended?.KoPoint;
                if (hasPrior && priorObj is TrackedHealthParts oldHealth && GameComponentEquivalence.SameHealthParts(oldHealth.Parts, oldHealth.KoPoint, c.HealthParts, curKo))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = f.Encode(codec, c);
                tracked = new TrackedHealthParts(c.HealthParts.ToArray(), curKo);
                return;
            case 2048:
                trackObject = true;
                if (hasPrior && priorObj is TrackedBounties oldBounties && GameComponentEquivalence.SameBounties((oldBounties.BaseGameHours, oldBounties.Values), c.Bounties, view.GameHours))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = GameHoursCountdownCodec.EncodeBounties(c.Bounties, view.GameHours);
                tracked = new TrackedBounties(view.GameHours, c.Bounties?.ToArray());
                return;
            case 2070:
                trackObject = true;
                if (hasPrior && GameComponentEquivalence.SameHud(priorObj as HudView, c.Hud))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = f.Encode(codec, c);
                tracked = c.Hud is null ? null : c.Hud with
                {
                    Stats = c.Hud.Stats.ToArray()
                };
                return;
            case 2071:
                trackObject = true;
                if (hasPrior && GameComponentEquivalence.SameItemGrid(priorObj as InventoryView, c.ItemGrid))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = f.Encode(codec, c);
                tracked = c.ItemGrid is null ? null : c.ItemGrid with
                {
                    Items = c.ItemGrid.Items.ToArray()
                };
                return;
            case 2088:
                trackObject = true;
                (double BaseGameHours, PrisonView Value)? oldPrison = priorObj is TrackedPrison tp ? (tp.BaseGameHours, tp.Value) : null;
                if (hasPrior && GameComponentEquivalence.SamePrison(oldPrison, c.Prison, view.GameHours))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = GameHoursCountdownCodec.EncodePrison(c.Prison, view.GameHours);
                tracked = c.Prison is { } curPrison ? new TrackedPrison(view.GameHours, curPrison) : null;
                return;
            case 2095:
                trackObject = true;
                if (hasPrior && GameComponentEquivalence.SameLean(priorObj as System.Numerics.Quaternion?, c.Lean))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = GameComponentSchema.EncodeLean(c.Lean);
                tracked = c.Lean;
                return;
            case 2097:
                trackObject = true;
                if (hasPrior && priorObj is IReadOnlyList<MeterReading?> oldMeters && GameComponentEquivalence.SameMeters(oldMeters, c.Meters))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = ModPresentationCodec.EncodeMeterBars(c.Meters, _previous[(entity, GameComponentSchema.MeterTooltipsField)]);
                tracked = c.Meters.ToArray();
                return;
            case 2098:
                trackObject = true;
                if (hasPrior && priorObj is IReadOnlyList<float> oldSkills && GameComponentEquivalence.SameModSkills(oldSkills, c.ModSkills))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = ModPresentationCodec.EncodeSkills(c.ModSkills);
                tracked = c.ModSkills.ToArray();
                return;
            case 2102:
                trackObject = true;
                var definitions = (TrackedEffectDefinitions)_previousObjects[(entity, GameComponentSchema.EffectDefinitionsField)]!;
                if (hasPrior && priorObj is StatusEffectPresentationCodec.Times oldEffects
                    && StatusEffectPresentationCodec.SameTimes(oldEffects, c.Effects, view.Snapshot.Tick, view.SimulationStepSeconds,
                        definitions.Digest, definitions.Indices))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                data = StatusEffectPresentationCodec.EncodeTimes(c.Effects, view.Snapshot.Tick, view.SimulationStepSeconds,
                    _previous[(entity, GameComponentSchema.EffectDefinitionsField)], definitions.Indices);
                tracked = StatusEffectPresentationCodec.DecodeTimes(data);
                return;
            default:
                trackObject = false;
                tracked = null;
                data = f.Encode(codec, c);
                return;
        }
    }

    /// <summary>
    /// Retains definitions while this character supplies a details panel. Repeated effect removal and reapplication send only small readings;
    /// deselection, inspection withdrawal and entity withdrawal clear the cache rather than retaining every previously inspected NPC's text.
    /// </summary>
    void CaptureEffectDefinitions(ulong entity, CharacterSnapshot character, out byte[] bytes, out TrackedEffectDefinitions tracked)
    {
        var key = (entity, GameComponentSchema.EffectDefinitionsField);
        var values = character.Effects;
        bool retain = character.Inspected || character.FirstSelected || values.Count > 0;
        var previous = _previousObjects.GetValueOrDefault(key) as TrackedEffectDefinitions;
        if (previous is not null && (retain || previous.Values.Count == 0) && values.All(value =>
            previous.Indices.TryGetValue(value.Effect.Id, out int index)
            && StatusEffectPresentationCodec.SameDefinition(previous.Values[index].Effect, value.Effect)))
        {
            bytes = _previous[key];
            tracked = previous;
            return;
        }

        var definitions = retain && previous is not null ? previous.Values.ToList() : new List<StatusEffectView>();
        var indices = definitions.Select((value, index) => (value.Effect.Id, index))
            .ToDictionary(p => p.Id, p => p.index, StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (indices.TryGetValue(value.Effect.Id, out int index)) definitions[index] = value;
            else
            {
                indices.Add(value.Effect.Id, definitions.Count);
                definitions.Add(value);
            }
        }

        if (!StatusEffectPresentationCodec.DefinitionsFit(definitions))
        {
            definitions = values.ToList();
            indices = definitions.Select((value, index) => (value.Effect.Id, index))
                .ToDictionary(p => p.Id, p => p.index, StringComparer.Ordinal);
        }

        bytes = StatusEffectPresentationCodec.EncodeDefinitions(definitions);
        tracked = new(StatusEffectPresentationCodec.Detach(definitions), indices, SHA256.HashData(bytes));
    }

    /// <summary>
    /// Reuses unchanged tooltip metadata. Large changing text coalesces the entire meter presentation so the visible bars and tooltip
    /// stay from one capture; only the latest capture is sent when due. New slots, hiding slots and withdrawing text publish immediately.
    /// </summary>
    IReadOnlyList<MeterReading?> CaptureMeterPresentation(ulong entity, IReadOnlyList<MeterReading?> meters,
        out byte[] bytes, out object tracked)
    {
        var key = (entity, GameComponentSchema.MeterTooltipsField);
        var prior = _previousObjects.GetValueOrDefault(key) as TrackedMeterTooltips;
        if (prior is not null && GameComponentEquivalence.SameMeterTooltips(prior.Values, meters))
        {
            bytes = _previous[key];
            tracked = prior;
            return meters;
        }

        bytes = ModPresentationCodec.EncodeMeterTooltips(meters);
        long now = _timeProvider.GetTimestamp();
        if (prior is not null && bytes.Length > LargeMeterTooltipBytes && CanDeferMeterTooltips(prior.Values, meters)
            && _timeProvider.GetElapsedTime(prior.SentAt, now) < LargeMeterTooltipInterval
            && _previousObjects.GetValueOrDefault((entity, (ushort)2097)) is IReadOnlyList<MeterReading?> lastSent)
        {
            bytes = _previous[key];
            tracked = prior;
            return lastSent;
        }

        tracked = new TrackedMeterTooltips(meters.ToArray(), now);
        return meters;
    }

    /// <summary>
    /// Visibility changes and explicit tooltip removal bypass coalescing, including authority or scope withdrawal while paused.
    /// </summary>
    static bool CanDeferMeterTooltips(IReadOnlyList<MeterReading?> prior, IReadOnlyList<MeterReading?> current)
    {
        if (prior.Count != current.Count) return false;
        for (int i = 0; i < prior.Count; i++)
        {
            if (prior[i].HasValue != current[i].HasValue) return false;
            if (!string.IsNullOrEmpty(prior[i]?.Tooltip) && string.IsNullOrEmpty(current[i]?.Tooltip)) return false;
        }

        return true;
    }

    /// <summary>
    /// While reliable component bulk is busy, capture only already-announced roots without encoding fields or advancing their delivery baseline.
    /// </summary>
    public GameStateMotionPublication CaptureMotionOnly(PlayerWorldView view)
    {
        var source = new RecipientCaptureIdentity(view.World, view.Player, view.ConnectionGeneration);
        if (_identity is null)
            return new([], []);
        if (_identity != source)
            throw new InvalidDataException("Publisher recipient changed.");
        if (view.Snapshot.Characters.Count > 4096)
            throw new InvalidDataException("Recipient entity subscription exceeds protocol bound.");
        var current = new HashSet<ulong>();
        _observers.Build(view.ObservationAnchors);
        var captures = new List<GameMotionCapture>();
        var withdrawals = new List<(ulong Entity, uint Generation)>();
        foreach (var character in view.Snapshot.Characters)
        {
            ulong entity = entityOf(character.Id);
            if (entity == 0 || !current.Add(entity))
                throw new InvalidDataException("Missing or duplicate character entity.");
            if (!_entities.TryGetValue(entity, out var known) || _motionRetired.Contains(entity))
                continue;
            if (known.Id != character.Id)
            {
                withdrawals.Add((entity, known.Generation));
                _motionRetired.Add(entity);
                _motion.Remove(entity);
                continue;
            }

            captures.Add(CaptureRoot(view, character, entity, known.Generation, spawn: false));
        }

        foreach (var gone in _entities.Where(p => !current.Contains(p.Key) && !_motionRetired.Contains(p.Key)))
        {
            withdrawals.Add((gone.Key, gone.Value.Generation));
            _motionRetired.Add(gone.Key);
            _motion.Remove(gone.Key);
        }

        return new(captures.AsReadOnly(), withdrawals.AsReadOnly());
    }

    GameMotionCapture CaptureRoot(PlayerWorldView view, CharacterSnapshot c, ulong entity, uint generation, bool spawn)
    {
        _motion.TryGetValue(entity, out var beforeMotion);
        Vector3 velocity = !spawn && beforeMotion.Tick == view.Snapshot.Tick && beforeMotion.Record.Position == c.Position ? beforeMotion.Record.Velocity : Vector3.Zero;
        if (!spawn && beforeMotion.Tick < view.Snapshot.Tick)
            velocity = MotionDeltaCodec.Velocity(c.Position, beforeMotion.Record.Position,
                checked((ulong)(view.Snapshot.Tick - beforeMotion.Tick)), view.SimulationStepSeconds);
        MotionFlags flags = velocity.LengthSquared() > .000001f ? MotionFlags.Moving : MotionFlags.None;
        if (!c.CarriedBy.IsNone)
            flags |= MotionFlags.Carried;
        if (c.Ragdoll is not null)
            flags |= MotionFlags.Ragdoll;
        if (c.UpperBodyTechniques)
            flags |= MotionFlags.UpperBodyTechniques;
        var root = new MotionRecord(entity, generation, spawn ? 1 : beforeMotion.Record.Revision, c.Position, velocity, c.Yaw, flags, c.DrawYaw);
        if (!spawn && !MotionDatagramCodec.SamePayload(root, beforeMotion.Record))
            root = root with
            {
                Revision = checked(root.Revision + 1)
            };
        _motion[entity] = (root, view.Snapshot.Tick);
        return new(root, Relevance(view, c));
    }

    /// <summary>
    /// Keep all interaction and combat roots responsive. Only passive motion uses ground distance to the nearest authorized observer.
    /// </summary>
    MotionRelevance Relevance(PlayerWorldView view, CharacterSnapshot c)
    {
        if (c.Controller == view.Player) return MotionRelevance.Controlled;
        if (c.InCombat || c.Selected || c.Inspected) return MotionRelevance.Interactive;
        if (_observers.Count == 0) return MotionRelevance.Near;

        var query = (Anchors: view.ObservationAnchors, Point: new Vector2(c.Position.X, c.Position.Z), Near: false);
        _observers.Query(c.Position.X, c.Position.Z, World.PlayerNearRadius, ref query, CheckDistance);
        return query.Near ? MotionRelevance.Near : MotionRelevance.Far;

        static void CheckDistance(int index, ref (IReadOnlyList<Vector3> Anchors, Vector2 Point, bool Near) state)
        {
            if (state.Near) return;
            var anchor = state.Anchors[index];
            state.Near = Vector2.DistanceSquared(state.Point, new(anchor.X, anchor.Z)) <= World.PlayerNearRadius * World.PlayerNearRadius;
        }
    }

    internal static void WriteValue(BinaryWriter writer, byte[] data)
    {
        writer.Write(data.Length);
        writer.Write(data);
    }
}

internal static class GameStateWire
{
    internal const int MaximumBytes = 32 * 1024 * 1024, FrameBytes = 4096, HeaderBytes = 76;

    /// <summary>
    /// Leaves room in a bulk transfer for every game frame header and the per-frame length prefix.
    /// </summary>
    internal const int MaximumBulkPayloadBytes = MaximumBytes
        - ((MaximumBytes + FrameBytes - HeaderBytes - 1) / (FrameBytes - HeaderBytes)) * (HeaderBytes + sizeof(int));
    internal static IReadOnlyList<byte[]> Split(ulong session, ulong view, ulong sequence, bool baseline, byte[] payload, bool compress = false)
    {
        byte flags = (byte)(baseline ? 1 : 0);
        if (compress)
        {
            byte[] encoded = AbsolutePayloadCompression.Encode(payload, quality: 6);
            if (!ReferenceEquals(encoded, payload)) flags |= 2;
            payload = encoded;
        }
        int capacity = FrameBytes - HeaderBytes;
        byte[] hash = SHA256.HashData(payload);
        var result = new List<byte[]>();
        for (int offset = 0; offset < payload.Length; offset += capacity)
        {
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write("MGC1"u8);
            w.Write((ushort)21);
            w.Write(flags);
            w.Write((byte)0);
            w.Write(session);
            w.Write(view);
            w.Write(sequence);
            w.Write(payload.Length);
            w.Write(offset);
            int count = Math.Min(capacity, payload.Length - offset);
            w.Write(count);
            w.Write(hash);
            w.Write(payload, offset, count);
            result.Add(stream.ToArray());
        }

        return result.AsReadOnly();
    }
}

/// <summary>Authorized domain replica and animation feed. Recreate for a new authenticated view epoch.
/// Per-field revisions and entity tombstones prevent late bulk from undoing private withdrawal or despawn.</summary>
public sealed partial class GameStateReplica(WorldViewCodec codec, ulong sessionEpoch, ulong viewEpoch)
{
    /// <summary>Presentation-only linear prediction cap, in simulation seconds. No angular prediction,
    /// carry or ragdoll extrapolation. Authority state and gameplay queries always remain unchanged.</summary>
    public const double MaximumMotionExtrapolationSeconds = .250;
    readonly Dictionary<ulong, Entity> _entities = new();
    readonly Dictionary<ulong, (uint Generation, ulong Revision)> _withdrawn = new();
    readonly Dictionary<(ulong Entity, ushort Field), ulong> _revisions = new();
    readonly Dictionary<(ulong Entity, ushort Field), byte[]> _valueDigests = new();
    readonly Dictionary<(ulong Entity, uint Generation, ushort Field), (ulong Revision, long Tick, byte[] Value, int ExpandedBytes)> _deferred = new();
    /// <summary>
    /// Deferred values reserve both their encoded storage and their potential decoded output before any entity declaration arrives.
    /// </summary>
    int _deferredBytes;
    readonly Dictionary<CharacterId, GamePresentationSource> _presentationSources = new();
    PlayerWorldView? _view;
    ulong _clockRevision, _departuresRevision;
    Meitou.Data.World.WeatherTime _weatherTime;
    readonly PublicationStaging _lifecycleStaging = new();
    ulong _latestServerTick;
    double _presentedTick;
    bool _initialized, _failed;
    readonly AnimationDescriptorCatalog _animationDescriptors = new();
    sealed class Entity(CharacterSnapshot character, uint generation)
    {
        /// <summary>
        /// The complete independently revisioned meter components for this interest generation; withdrawal discards both together.
        /// </summary>
        internal readonly MeterPresentationState Meters = new();

        /// <summary>
        /// Complete panel encodings for this generation. Only exposed detail fields allocate storage.
        /// </summary>
        internal Dictionary<ushort, byte[]>? Panels;

        /// <summary>
        /// Definitions and tick-anchored readings share this entity generation's withdrawal boundary.
        /// </summary>
        internal readonly StatusEffectPresentationState Effects = new();

        /// <summary>
        /// Latest absolute tints survive independent base-appearance updates and share this generation's lifecycle fence.
        /// </summary>
        internal LookTint[] Tints = [];

        internal CharacterSnapshot Character = character;
        internal uint Generation = generation;
        internal ulong DeclarationRevision;
        internal uint MotionRevision;
        internal AnimationTimeline? Animation;
        internal (double BaseGameHours, PrisonView Value)? PrisonTerm;
        internal bool HasPrisonTerm;
        internal (double BaseGameHours, BountyLine[]? Values) BountyTerms = (0.0, []);
        internal bool HasBountyTerms;
        internal readonly List<(ulong Tick, Vector3 Position, float Yaw, float DrawYaw, ulong Publication, ulong PacketSequence, uint Revision, bool Checkpoint, bool UpperBodyTechniques)> History = [];
        internal MotionRecord? LastMotion;
    }

    public GamePresentationSource? LatestMotionSource(CharacterId id)
    {
        var entity = _entities.Values.FirstOrDefault(e => e.Character.Id == id);
        if (entity is null || entity.History.Count == 0)
            return null;
        var root = entity.History[^1];
        return new(root.Publication, root.Tick, root.PacketSequence, root.Revision, root.Checkpoint);
    }

    public GamePresentationSource? PresentationSource(CharacterId id) => _presentationSources.TryGetValue(id, out var source) ? source : null;
    public IReadOnlyList<GameEntityDeparture> LastDepartures { get; private set; } = [];
    public ulong LatestServerTick => _latestServerTick;
    /// <summary>Authenticated receive adapter's shared monotonic clock. Invoked after validating a
    /// publication clock and before applying any playback records, including staged initial entry.</summary>
    public Func<ulong, double, float, double>? ObservePresentationClock { get; set; }
    /// <summary>
    /// Hydration is confined to output; raw replica items never retain a tag from an earlier definition table.
    /// </summary>
    readonly ItemTagProjection _itemTags = new();

    public PlayerWorldView? View => _initialized && !_failed && _view is { } view ? _itemTags.Join(view) : null;
    public IReadOnlyDictionary<ulong, AnimationTimeline> AnimationTimelines => _entities.Where(p => p.Value.Animation is not null).ToDictionary(p => p.Key, p => p.Value.Animation!);

    sealed class PublicationStaging
    {
        byte[]? _buffer, _digest;
        ulong _sequence;
        bool _baseline, _compressed;
        int _offset;

        internal bool Active => _buffer is not null;

        internal bool TryComplete(ReadOnlySpan<byte> frame, ulong sessionEpoch, ulong viewEpoch,
            out byte[] complete, out ulong sequence, out bool baseline, out bool compressed)
        {
            complete = [];
            sequence = 0;
            baseline = false;
            compressed = false;
            if (frame.Length < GameStateWire.HeaderBytes || frame.Length > GameStateWire.FrameBytes)
                throw new InvalidDataException("Invalid game frame length.");
            using var input = new MemoryStream(frame.ToArray(), false);
            using var r = new BinaryReader(input);
            if (!r.ReadBytes(4).AsSpan().SequenceEqual("MGC1"u8) || r.ReadUInt16() != 21)
                throw new InvalidDataException("Unknown game frame.");
            byte flags = r.ReadByte(), reserved = r.ReadByte();
            if ((flags & ~3) != 0 || reserved != 0)
                throw new InvalidDataException("Unknown game frame flags.");
            ulong session = r.ReadUInt64(), epoch = r.ReadUInt64();
            sequence = r.ReadUInt64();
            int length = r.ReadInt32(), offset = r.ReadInt32(), count = r.ReadInt32();
            byte[] hash = r.ReadBytes(32);
            if (session != sessionEpoch || epoch != viewEpoch)
                return false;
            bool validLength = length > 0 && length <= GameStateWire.MaximumBytes;
            bool validSlice = count > 0 && offset >= 0 && offset <= length - count;
            if (sequence == 0 || !validLength || !validSlice)
                throw new InvalidDataException("Invalid game frame bounds.");
            if (input.Length - input.Position != count)
                throw new InvalidDataException("Invalid game frame bounds.");
            baseline = (flags & 1) != 0;
            compressed = (flags & 2) != 0;
            if (offset == 0)
            {
                if (_buffer is not null)
                    throw new InvalidDataException("Concurrent game publications exceed staging bound.");
                _buffer = new byte[length];
                _digest = hash;
                _sequence = sequence;
                _baseline = baseline;
                _compressed = compressed;
                _offset = 0;
            }
            bool sameHeader = _buffer is not null && _sequence == sequence && _buffer.Length == length;
            bool sameFlags = _baseline == baseline && _compressed == compressed;
            bool sameSlice = _offset == offset && hash.AsSpan().SequenceEqual(_digest);
            if (!sameHeader || !sameFlags || !sameSlice)
                throw new InvalidDataException("Noncontiguous game publication.");
            frame[GameStateWire.HeaderBytes..].CopyTo(_buffer.AsSpan(offset));
            _offset += count;
            if (_offset != length)
                return false;
            complete = _buffer!;
            _buffer = null;
            if (!SHA256.HashData(complete).AsSpan().SequenceEqual(_digest))
                throw new InvalidDataException("Game publication digest mismatch.");
            return true;
        }
    }

    public bool Apply(ReadOnlySpan<byte> frame) => ApplyFrame(_lifecycleStaging, frame);

    public bool ApplyPacked(ReadOnlySpan<byte> packed)
    {
        var staging = new PublicationStaging();
        bool applied = false;
        GameViewProtocol.Unpack(packed, bytes => applied |= ApplyFrame(staging, bytes.Span));
        if (staging.Active)
            throw new InvalidDataException("Noncontiguous game publication.");
        return applied;
    }

    bool ApplyFrame(PublicationStaging staging, ReadOnlySpan<byte> frame)
    {
        if (_failed || sessionEpoch == 0 || viewEpoch == 0)
            throw new InvalidDataException("Game replica has failed closed or has no epoch.");
        if (!staging.TryComplete(frame, sessionEpoch, viewEpoch, out var complete, out ulong sequence, out bool baseline, out bool compressed))
            return false;
        try
        {
            if (compressed) complete = AbsolutePayloadCompression.Expand(complete);
            ApplyPublication(complete, sequence, baseline);
            return true;
        }
        catch
        {
            FailClosed();
            throw;
        }
    }

    void FailClosed()
    {
        _failed = true;
        _initialized = false;
        _view = null;
        foreach (var entity in _entities.Values)
            entity.Animation?.Withdraw();
        _entities.Clear();
        _revisions.Clear();
        _valueDigests.Clear();
        _withdrawn.Clear();
        _deferred.Clear();
        _deferredBytes = 0;
        _presentationSources.Clear();
        _collections.Clear();
        _animationDescriptors.Clear();
        _criticalEventFragment = null;
        _criticalVisualManifest = null;
        _latestServerTick = 0;
    }

    void ApplyPublication(byte[] bytes, ulong revision, bool baseline)
    {
        using var stream = new MemoryStream(bytes, false);
        using var r = new BinaryReader(stream);
        long expandedBytes = bytes.Length;
        void ReserveExpanded(long extra)
        {
            expandedBytes += extra;
            if (expandedBytes > GameStateWire.MaximumBytes)
                throw new InvalidDataException("Expanded game publication exceeds bulk bound.");
        }
        try
        {
            var world = new Guid(r.ReadBytes(16));
            var player = codec.DecodeComponent<PlayerId>(ReadValue(r));
            ulong connection = r.ReadUInt64(), publication = r.ReadUInt64();
            double hours = r.ReadDouble(), scale = r.ReadDouble();
            float step = r.ReadSingle();
            long tick = r.ReadInt64();
            ulong stateRevision = r.ReadUInt64();
            var sourceWeatherTime = new Meitou.Data.World.WeatherTime(r.ReadInt32(), r.ReadDouble());
            if (!double.IsFinite(sourceWeatherTime.Hours) || sourceWeatherTime.Hours < 0 || sourceWeatherTime.Hours >= 24)
                throw new InvalidDataException("Invalid weather clock.");
            if (world == Guid.Empty || player.IsNone || connection == 0 || tick < 0 || !double.IsFinite(hours) || !double.IsFinite(scale) || scale < 0 || !float.IsFinite(step) || step <= 0)
                throw new InvalidDataException("Invalid game clock/recipient.");
            _latestServerTick = Math.Max(_latestServerTick, (ulong)tick);
            if (_view is not null && (_view.World != world || _view.Player != player || _view.ConnectionGeneration != connection))
                throw new InvalidDataException("Game recipient changed.");
            _view ??= new(world, player, connection, 0, hours, new(tick, []), [], []);
            // Terrain continuations keep their original authority stamp while the lifecycle lane can advance the clock.
            if (revision > _clockRevision && publication >= _view.Publication)
            {
                _view = _view with
                {
                    Publication = publication,
                    GameHours = hours,
                    TimeScale = scale,
                    SimulationStepSeconds = step,
                    Snapshot = _view.Snapshot with
                    {
                        Tick = tick,
                        StateRevision = stateRevision
                    }
                };
                _clockRevision = revision;
                _weatherTime = sourceWeatherTime;
            }

            if (ObservePresentationClock is { } observeClock)
                AdvancePresentation(observeClock(_latestServerTick, _view.TimeScale, _view.SimulationStepSeconds));
            bool researchChanged = baseline;
            var departures = new List<GameEntityDeparture>();
            int count = r.ReadInt32();
            if (count < 0 || count > 1_000_000 || count > (stream.Length - stream.Position) / 19)
                throw new InvalidDataException("Invalid game record count.");
            for (int i = 0; i < count; i++)
            {
                byte kind = r.ReadByte();
                ulong entity = r.ReadUInt64();
                uint generation = r.ReadUInt32();
                ushort field = r.ReadUInt16();
                byte[] value = ReadValue(r);
                int valueBytes = kind == 2 ? GameComponentSchema.ExpandedSize(field, value)
                    : kind == 7 && GameCollectionSchema.Ids.Contains(field) ? GameCollectionSchema.ExpandedEntrySize(field, value)
                    : value.Length;
                ReserveExpanded(valueBytes - (long)value.Length);
                if (kind == 9)
                {
                    if (entity != 0 || generation != 0 || field != 3003)
                        throw new InvalidDataException("Invalid animation descriptor envelope.");
                    _animationDescriptors.ApplyDefinition(value);
                }
                else if (kind == 1)
                {
                    if (entity == 0 || generation == 0 || field != 0)
                        throw new InvalidDataException("Invalid entity declaration.");
                    if (_withdrawn.TryGetValue(entity, out var fence) && (generation <= fence.Generation || revision <= fence.Revision))
                        continue;
                    var id = codec.DecodeComponent<CharacterId>(value);
                    if (!_entities.TryGetValue(entity, out var e) || generation > e.Generation)
                    {
                        if (_entities.Count + _withdrawn.Count >= 4096 && !_withdrawn.ContainsKey(entity) && !_entities.ContainsKey(entity))
                            throw new InvalidDataException("Recipient entity fence bound exceeded.");
                        e?.Animation?.Withdraw();
                        _entities[entity] = e = new(new(id, null, default, 0, []), generation);
                        foreach (var key in _revisions.Keys.Where(k => k.Entity == entity).ToArray())
                        {
                            _revisions.Remove(key);
                            _valueDigests.Remove(key);
                        }
                    }

                    if (e.Generation == generation && e.Character.Id != id)
                        throw new InvalidDataException("Conflicting entity identity.");
                    e.DeclarationRevision = Math.Max(e.DeclarationRevision, revision);
                }
                else if (kind is 3 or 4)
                {
                    if (entity == 0 || generation == 0 || field != 0 || value.Length != 0)
                        throw new InvalidDataException("Invalid entity withdrawal.");
                    if (!_withdrawn.ContainsKey(entity) && !_entities.ContainsKey(entity) && _entities.Count + _withdrawn.Count >= 4096)
                        throw new InvalidDataException("Recipient withdrawal fence bound exceeded.");
                    if (!_withdrawn.TryGetValue(entity, out var fence) || generation > fence.Generation || revision > fence.Revision)
                    {
                        _withdrawn[entity] = (generation, revision);
                        departures.Add(new(entity, generation, kind == 4 ? GameDepartureReason.Destroyed : GameDepartureReason.OutOfScope));
                    }

                    if (_entities.TryGetValue(entity, out var e) && e.Generation <= generation && e.DeclarationRevision <= revision)
                    {
                        e.Animation?.Withdraw();
                        _entities.Remove(entity);
                        _presentationSources.Remove(e.Character.Id);
                        foreach (var key in _revisions.Keys.Where(k => k.Entity == entity).ToArray())
                        {
                            _revisions.Remove(key);
                            _valueDigests.Remove(key);
                        }
                    }
                }
                else if (kind is 6 or 7 or 8)
                    ApplyCollection(kind, entity, generation, field, value, revision);
                else if (kind == 5)
                    ApplyCriticalEventFragment(entity, generation, field, value, revision, ReserveExpanded);
                else if (kind == 10)
                    ApplyCriticalVisualManifest(entity, generation, field, value, revision, ReserveExpanded);
                else if (kind == 2)
                {
                    var key = (entity, field);
                    ulong priorRevision = _revisions.GetValueOrDefault(key);
                    if (priorRevision > revision)
                        continue;
                    if (priorRevision == revision)
                    {
                        if (!SHA256.HashData(value).AsSpan().SequenceEqual(_valueDigests[key]))
                            throw new InvalidDataException("Conflicting component at the same revision.");
                        continue;
                    }

                    if (entity == 0)
                    {
                        if (generation != 0)
                            throw new InvalidDataException("Invalid global field generation.");
                        researchChanged |= field is 3 or 4 or 1050 or 1085;
                        var vf = GameComponentSchema.ViewFields.FirstOrDefault(f => f.Id == field);
                        if (vf is not null)
                            _view = vf.Apply(codec, _view, value);
                        else if (GameComponentSchema.SnapshotFields.FirstOrDefault(f => f.Id == field)is { } sf)
                            _view = _view with
                            {
                                Snapshot = sf.Apply(codec, _view.Snapshot, value)
                            };
                        else
                            throw new InvalidDataException("Unknown global component.");
                    }
                    else
                    {
                        if (!_entities.TryGetValue(entity, out var e) || e.Generation != generation)
                        {
                            if (generation == 0)
                                throw new InvalidDataException("Missing character generation.");
                            if (_withdrawn.TryGetValue(entity, out var fence) && generation <= fence.Generation)
                                continue;
                            var pendingKey = (entity, generation, field);
                            if (!_deferred.TryGetValue(pendingKey, out var prior) || revision > prior.Revision)
                            {
                                int retained = _deferredBytes - prior.ExpandedBytes + valueBytes;
                                if (retained > 256 * 1024 || _deferred.Count >= 4096 && !_deferred.ContainsKey(pendingKey))
                                    throw new InvalidDataException("Prebaseline lifecycle history overflow.");
                                _deferred[pendingKey] = (revision, tick, value, valueBytes);
                                _deferredBytes = retained;
                            }

                            continue;
                        }

                        ApplyEntityField(e, entity, generation, field, value, tick, publication);
                    }

                    _revisions[key] = revision;
                    _valueDigests[key] = SHA256.HashData(value);
                }
                else
                    throw new InvalidDataException("Unknown game record kind.");
            }

            if (stream.Position != stream.Length)
                throw new InvalidDataException("Trailing game publication data.");
            foreach (var pending in _deferred.ToArray())
            {
                var key = (pending.Key.Entity, pending.Key.Field);
                bool fenced = _withdrawn.TryGetValue(pending.Key.Entity, out var fence) && pending.Key.Generation <= fence.Generation;
                bool known = _entities.TryGetValue(pending.Key.Entity, out var entity) && entity.Generation == pending.Key.Generation;
                if (!fenced && !known)
                    continue;
                if (!fenced && pending.Value.Revision > _revisions.GetValueOrDefault(key))
                {
                    if (pending.Value.Revision != revision) ReserveExpanded(pending.Value.ExpandedBytes + 19L);
                    ApplyEntityField(entity!, pending.Key.Entity, pending.Key.Generation, pending.Key.Field, pending.Value.Value, pending.Value.Tick, publication);
                    _revisions[key] = pending.Value.Revision;
                    _valueDigests[key] = SHA256.HashData(pending.Value.Value);
                }

                _deferred.Remove(pending.Key);
                _deferredBytes -= pending.Value.ExpandedBytes;
            }

            if (revision >= _departuresRevision)
            {
                LastDepartures = departures.AsReadOnly();
                _departuresRevision = revision;
            }

            RefreshCollections(_initialized || baseline);
            if (_view.Weather is { } weather)
                _view = _view with
                {
                    Weather = weather with
                    {
                        Time = _weatherTime
                    }
                };
            RefreshCharacters();
            if (baseline)
            {
                if (_collections.TryGetValue(1069, out var tags)) ItemTagCollection.RequireComplete(tags);
                foreach (ushort field in GameComponentSchema.ViewFields.Select(f => f.Id).Concat(GameComponentSchema.SnapshotFields.Select(f => f.Id)))
                    if (!_revisions.ContainsKey((0, field)))
                        throw new InvalidDataException("Incomplete baseline global schema.");
                foreach (var entity in _entities)
                    foreach (ushort field in GameComponentSchema.CharacterFields.Select(f => f.Id)
                        .Concat(GameComponentSchema.AuxiliaryCharacterFields.Keys).Concat(new ushort[] { 3000, 3001 }))
                        if (!_revisions.ContainsKey((entity.Key, field)))
                            throw new InvalidDataException("Incomplete baseline character schema.");
                _initialized = true;
            }

            if (_initialized)
            {
                if (researchChanged && _view.ActiveFaction >= 0) _view = JoinResearch(_view);
                WorldViewCodec.Validate(_view);
            }
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("Truncated game publication.", e);
        }
    }

    // Join once per affected publication. Older views can still be in use by the renderer.
    static PlayerWorldView JoinResearch(PlayerWorldView view)
    {
        var factions = view.Factions.ToArray();
        int index = Array.FindIndex(factions, f => f.Faction == view.ActiveFaction);
        if (index < 0) throw new InvalidDataException("Missing active faction for research.");
        factions[index] = factions[index] with { Research = view.Snapshot.Research };
        return view with { Factions = factions };
    }

    void ApplyEntityField(Entity e, ulong entity, uint generation, ushort field, byte[] value, long tick, ulong publication)
    {
        if (DetailPatch.Supports(field))
        {
            if (value[0] == 2)
            {
                var basis = e.Panels?.GetValueOrDefault(field) ?? throw new InvalidDataException("Missing character panel basis.");
                value = DetailPatch.Apply(basis, value);
            }
            else if (DetailPatch.CanAnchor(value)) (e.Panels ??= [])[field] = value;
            else e.Panels?.Remove(field);
        }

        if (field == 3000)
        {
            if (value.Length != 16)
                throw new InvalidDataException("Invalid initial root.");
            using var roots = new BinaryReader(new MemoryStream(value, false));
            var position = new Vector3(roots.ReadSingle(), roots.ReadSingle(), roots.ReadSingle());
            float yaw = roots.ReadSingle();
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) || !float.IsFinite(yaw))
                throw new InvalidDataException("Invalid root values.");
            if (e.MotionRevision == 0)
            {
                e.Character = e.Character with
                {
                    Position = position,
                    Yaw = yaw
                };
                if (e.History.Count == 0)
                    e.History.Add(((ulong)tick, position, yaw, e.Character.DrawYaw, publication, 0, 0, true, false));
            }
        }
        else if (field == 3001)
        {
            if (value.Length != 4)
                throw new InvalidDataException("Invalid draw yaw.");
            float yaw = BitConverter.ToSingle(value);
            if (float.IsInfinity(yaw))
                throw new InvalidDataException("Infinite draw yaw.");
            e.Character = e.Character with
            {
                DrawYaw = yaw
            };
            if (e.MotionRevision == 0 && e.History.Count == 1)
                e.History[0] = e.History[0] with
                {
                    DrawYaw = yaw
                };
        }
        else if (field == 3002)
        {
            e.Animation ??= new(new(sessionEpoch, viewEpoch, entity, generation));
            e.Animation.AdvanceTo(_presentedTick);
            var state = CompactAnimationPlaybackCodec.Decode(value, _animationDescriptors);
            if (e.Animation.Apply(new(sessionEpoch, viewEpoch, entity, generation), state) == AnimationApplyResult.NeedsResync)
                throw new InvalidDataException($"Animation transition queue overflow: entity={entity}, epoch={state.Epoch}, startTick={state.StartTick}, timelineTick={e.Animation.PresentedTick:R}, pending={e.Animation.PendingTransitions}, replicaTick={_presentedTick:R}, receivedTick={_latestServerTick}.");
        }
        else if (field == 2005)
        {
            var appearance = CharacterTintsCodec.DecodeAppearance(codec, value);
            e.Character = e.Character with { Appearance = appearance?.WithTints(e.Tints) };
        }
        else if (field == GameComponentSchema.AppearanceTintsField)
        {
            e.Tints = CharacterTintsCodec.Decode(value);
            e.Character = e.Character with { Appearance = e.Character.Appearance?.WithTints(e.Tints) };
        }
        else if (field == 2048)
        {
            e.BountyTerms = GameHoursCountdownCodec.DecodeBounties(value);
            e.HasBountyTerms = true;
            e.Character = e.Character with
            {
                Bounties = GameHoursCountdownCodec.ProjectBounties(e.BountyTerms, _view!.GameHours)
            };
        }
        else if (field == 2088)
        {
            e.PrisonTerm = GameHoursCountdownCodec.DecodePrison(value);
            e.HasPrisonTerm = true;
            e.Character = e.Character with
            {
                Prison = GameHoursCountdownCodec.ProjectPrison(e.PrisonTerm, _view!.GameHours)
            };
        }
        else if (field == 2097)
            e.Character = e.Character with { Meters = e.Meters.AcceptBars(value) };
        else if (field == GameComponentSchema.MeterTooltipsField)
            e.Character = e.Character with { Meters = e.Meters.AcceptTooltips(value) };
        else if (field == 2102)
        {
            e.Effects.AcceptTimes(value);
            e.Character = e.Character with { Effects = e.Effects.Project(_view!.Snapshot.Tick) };
        }
        else if (field == GameComponentSchema.EffectDefinitionsField)
        {
            e.Effects.AcceptDefinitions(value);
            e.Character = e.Character with { Effects = e.Effects.Project(_view!.Snapshot.Tick) };
        }
        else if (GameComponentSchema.CharacterFields.FirstOrDefault(f => f.Id == field)is { } cf)
            e.Character = cf.Apply(codec, e.Character, value);
        else
            throw new InvalidDataException("Unknown character component.");
    }

    static byte[] ReadValue(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > GameStateWire.MaximumBytes || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid game component length.");
        return reader.ReadBytes(length);
    }

    void RefreshCharacters()
    {
        if (_view is null)
            return;
        double hours = _view.GameHours;
        foreach (var e in _entities.Values)
        {
            e.Character = e.Character with { Effects = e.Effects.Project(_view.Snapshot.Tick) };
            if (e.HasPrisonTerm || e.HasBountyTerms)
            {
                e.Character = e.Character with
                {
                    Prison = e.HasPrisonTerm ? GameHoursCountdownCodec.ProjectPrison(e.PrisonTerm, hours) : e.Character.Prison,
                    Bounties = e.HasBountyTerms ? GameHoursCountdownCodec.ProjectBounties(e.BountyTerms, hours) : e.Character.Bounties,
                };
            }
        }

        _view = _view with
        {
            Snapshot = _view.Snapshot with
            {
                Characters = _entities.OrderBy(p => p.Key).Select(p => p.Value.Character).ToArray()
            }
        };
    }

    /// <summary>
    /// The receiver can acknowledge a batch only when the corresponding spawns have arrived on the reliable lane.
    /// </summary>
    internal bool HoldsMotionRoots(MotionDatagram packet) => packet.Records.All(root =>
        _entities.TryGetValue(root.EntityId, out var entity) && entity.Generation == root.InterestGeneration && entity.MotionRevision >= root.Revision);

    public bool ApplyMotion(MotionDatagram packet, bool checkpoint = false)
    {
        if (packet.Header.SessionEpoch != sessionEpoch || packet.Header.ViewEpoch != viewEpoch || _view is null || !_initialized || _failed)
            return false;
        if (packet.Header.AuthorityPublication == 0)
            throw new InvalidDataException("Game motion has no authority publication.");
        // Reuse complete codec validation with the appropriate expanded motion or canonical checkpoint bound.
        MotionDatagramCodec.ValidatePacket(packet, checkpoint);
        foreach (var motion in packet.Records)
            if (_entities.TryGetValue(motion.EntityId, out var current) && current.Generation == motion.InterestGeneration && motion.Revision == current.MotionRevision && current.LastMotion is { } old && !MotionDatagramCodec.SamePayload(old, motion))
                throw new InvalidDataException("Conflicting root at the same motion revision.");
        if (packet.Records.Any(m => _entities.TryGetValue(m.EntityId, out var entity) && entity.Generation == m.InterestGeneration && m.Revision >= entity.MotionRevision))
            _latestServerTick = Math.Max(_latestServerTick, packet.Header.ServerTick);
        bool changed = false;
        foreach (var motion in packet.Records)
            if (_entities.TryGetValue(motion.EntityId, out var e) && e.Generation == motion.InterestGeneration && motion.Revision > e.MotionRevision)
            {
                if (e.History.Count != 0 && packet.Header.ServerTick < e.History[^1].Tick)
                    continue;
                if ((motion.Flags & MotionFlags.Discontinuity) != 0 || e.LastMotion is { } last && ((last.Flags ^ motion.Flags) & (MotionFlags.Carried | MotionFlags.Ragdoll)) != 0)
                    e.History.Clear();
                if (e.History.Count != 0 && e.History[^1].Tick == packet.Header.ServerTick)
                    e.History.RemoveAt(e.History.Count - 1);
                bool upperBody = (motion.Flags & MotionFlags.UpperBodyTechniques) != 0;
                e.History.Add((packet.Header.ServerTick, motion.Position, motion.Yaw, motion.DrawYaw, packet.Header.AuthorityPublication,
                    packet.Header.PacketSequence, motion.Revision, checkpoint, upperBody));
                if (e.History.Count > 32)
                    e.History.RemoveAt(0);
                e.LastMotion = motion;
                e.Character = e.Character with
                {
                    Position = motion.Position,
                    Yaw = motion.Yaw,
                    DrawYaw = motion.DrawYaw,
                    UpperBodyTechniques = upperBody
                };
                e.MotionRevision = motion.Revision;
                changed = true;
            }

        if (changed)
            RefreshCharacters();
        return changed;
    }

    CharacterSnapshot Sample(Entity entity, double tick)
    {
        var character = entity.Character;
        if (entity.History.Count != 0)
        {
            var before = entity.History[0];
            var after = before;
            foreach (var point in entity.History)
            {
                if (point.Tick <= tick)
                    before = point;
                after = point;
                if (point.Tick >= tick)
                    break;
            }

            _presentationSources[character.Id] = new(after.Publication, after.Tick, after.PacketSequence, after.Revision, after.Checkpoint);
            float fraction = after.Tick > before.Tick ? (float)Math.Clamp((tick - before.Tick) / (after.Tick - before.Tick), 0, 1) : 0;
            float angle = MathF.IEEERemainder(after.Yaw - before.Yaw, MathF.Tau);
            character = character with
            {
                Position = Vector3.Lerp(before.Position, after.Position, fraction),
                Yaw = before.Yaw + angle * fraction,
                DrawYaw = InterpolateDrawYaw(before.DrawYaw, before.Yaw, after.DrawYaw, after.Yaw, fraction),
                UpperBodyTechniques = before.UpperBodyTechniques
            };
            if (tick > after.Tick && _view is { TimeScale: > 0 } && entity.LastMotion is { } motion && motion.Revision == after.Revision && (motion.Flags & MotionFlags.Moving) != 0 && (motion.Flags & (MotionFlags.Carried | MotionFlags.Ragdoll | MotionFlags.Discontinuity)) == 0)
            {
                double seconds = Math.Min(MaximumMotionExtrapolationSeconds, (tick - after.Tick) * _view.SimulationStepSeconds);
                var predicted = after.Position + motion.Velocity * (float)seconds;
                if (float.IsFinite(predicted.X) && float.IsFinite(predicted.Y) && float.IsFinite(predicted.Z))
                    character = character with
                    {
                        Position = predicted
                    };
            }
        }

        if (entity.Animation is { } animation)
            character = character with
            {
                Animations = animation.Sample(tick)
            };
        return character;
    }

    static float InterpolateDrawYaw(float before, float beforeYaw, float after, float afterYaw, float fraction)
    {
        if (float.IsNaN(before) && float.IsNaN(after))
            return float.NaN;
        float from = float.IsNaN(before) ? beforeYaw : before;
        float to = float.IsNaN(after) ? afterYaw : after;
        return from + MathF.IEEERemainder(to - from, MathF.Tau) * fraction;
    }

    public PlayerWorldView? Present(double tick)
    {
        AdvancePresentation(tick);
        if (_view is null || !_initialized || _failed)
            return null;
        return _itemTags.Join(_view with
        {
            Snapshot = _view.Snapshot with
            {
                Characters = _entities.OrderBy(p => p.Key).Select(p => Sample(p.Value, _presentedTick)).ToArray()
            }
        });
    }

    public void AdvancePresentation(double tick)
    {
        if (!double.IsFinite(tick) || tick < 0 || tick > AnimationPlaybackValidation.MaximumTick)
            throw new ArgumentOutOfRangeException(nameof(tick));
        _presentedTick = Math.Max(_presentedTick, tick);
        foreach (var entity in _entities.Values)
            entity.Animation?.AdvanceTo(_presentedTick);
    }
}
