using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Meitou.Data.World;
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
    /// Shared per-codec encoded payload cache for immutable <see cref="CharacterAppearance"/> instances viewed by multiple players.
    /// </summary>
    static readonly ConditionalWeakTable<WorldViewCodec, ConditionalWeakTable<CharacterAppearance, byte[]>> SharedAppearances = new();

    /// <summary>
    /// Authority-owner copies of this recipient's observed ragdolls, independent of the worker's publication baseline.
    /// </summary>
    readonly Dictionary<CharacterId, BonePose> _ragdollPoses = [];

    /// <summary>
    /// Characters whose ragdolls are present in the current detach pass, used to prune departed poses.
    /// </summary>
    readonly HashSet<CharacterId> _ragdollCurrent = [];

    /// <summary>
    /// Reusable list for pruning departed ragdoll pose keys without LINQ allocations.
    /// </summary>
    readonly List<CharacterId> _ragdollDeparted = [];

    /// <summary>
    /// Reusable publication serialization buffer; shrinks after oversized baselines so steady-state ticks allocate nothing.
    /// </summary>
    readonly PublicationBuffer _buffer = new();

    /// <summary>
    /// Reusable entity set for tracking currently observed entities during capture.
    /// </summary>
    readonly HashSet<ulong> _currentEntities = [];

    /// <summary>
    /// Reusable record list for assembling one publication before wire framing.
    /// </summary>
    readonly List<PublicationRecord> _records = [];

    /// <summary>
    /// Reusable list for collecting departed entity ids without LINQ allocations.
    /// </summary>
    readonly List<ulong> _goneEntities = [];

    /// <summary>
    /// Previous detached character snapshots by entity id for zero-allocation scalar/null change checks.
    /// </summary>
    readonly Dictionary<ulong, CharacterSnapshot> _previousCharacters = [];

    /// <summary>
    /// Bitmask of character list fields that were empty on the last capture, protecting against in-place list mutations.
    /// </summary>
    readonly Dictionary<ulong, uint> _previousCharacterEmptyLists = [];

    /// <summary>
    /// Last captured world snapshot and empty-collection bitmask for skipping unchanged global scalar/null/empty fields.
    /// </summary>
    WorldSnapshot? _previousSnapshot;

    /// <summary>
    /// Bitmask of snapshot collection fields that were empty on the last capture.
    /// </summary>
    ulong _previousSnapshotEmptyLists;

    /// <summary>
    /// Last captured recipient view for skipping unchanged view scalar/null fields.
    /// </summary>
    PlayerWorldView? _previousView;

    /// <summary>
    /// Cached encoded recipient player id bytes, constant for this publisher's lifetime.
    /// </summary>
    byte[]? _encodedPlayer;

    /// <summary>
    /// Player id corresponding to <see cref="_encodedPlayer"/>.
    /// </summary>
    PlayerId _encodedPlayerId;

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
    /// <summary>
    /// Detaches mutable per-character buffers on the authority owner thread before worker encoding.
    /// Sealed appearances are already immutable and shared directly without cloning.
    /// </summary>
    public PlayerWorldView DetachForEncoding(PlayerWorldView view)
    {
        var sourceCharacters = view.Snapshot.Characters;
        if (sourceCharacters.Count > 4096)
            throw new InvalidDataException("Recipient entity subscription exceeds protocol bound.");

        _ragdollCurrent.Clear();
        CharacterSnapshot[] detached = sourceCharacters.Count == 0 ? [] : new CharacterSnapshot[sourceCharacters.Count];
        for (int i = 0; i < sourceCharacters.Count; i++)
        {
            var c = sourceCharacters[i];
            var look = c.Appearance is null ? null
                : c.Appearance.IsDisplayImmutable ? c.Appearance
                : CharacterAppearance.FromDisplay(codec.CaptureAppearance(c.Appearance));
            detached[i] = c with
            {
                Animations = c.Animations.Count == 0 ? [] : CopyList(c.Animations),
                Ragdoll = DetachRagdoll(c),
                Appearance = look,
                Turret = c.Turret is { } turret ? turret with { Angles = turret.Angles is null ? null : [.. turret.Angles] } : null,
                Meters = c.Meters.Count == 0 ? [] : CopyList(c.Meters),
                ModSkills = c.ModSkills.Count == 0 ? [] : CopyList(c.ModSkills),
                Effects = c.Effects.Count == 0 ? [] : StatusEffectPresentationCodec.Detach(c.Effects),
                BoneMeshes = c.BoneMeshes.Count == 0 ? [] : CopyList(c.BoneMeshes),
            };
        }

        PruneDepartedRagdolls();
        return view with
        {
            Snapshot = view.Snapshot with { Characters = detached },
        };
    }

    /// <summary>
    /// Copies a non-empty list into an owned array without LINQ enumerator overhead.
    /// </summary>
    static T[] CopyList<T>(IReadOnlyList<T> source)
    {
        var copy = new T[source.Count];
        for (int i = 0; i < source.Count; i++) copy[i] = source[i];
        return copy;
    }

    /// <summary>
    /// Reuses an owned ragdoll pose only after exact comparison; <see cref="BonePose"/> permits in-place mutation.
    /// </summary>
    BonePose? DetachRagdoll(CharacterSnapshot character)
    {
        if (character.Ragdoll is not { } source) return null;
        if (!_ragdollCurrent.Add(character.Id)) throw new InvalidDataException("Duplicate character ragdoll capture.");

        _ragdollPoses.TryGetValue(character.Id, out var previous);
        if (RagdollPoseCodec.Same(previous, source)) return previous;

        var detached = RagdollPoseCodec.Copy(source)!;
        _ragdollPoses[character.Id] = detached;
        return detached;
    }

    /// <summary>
    /// Releases ragdoll copies for characters that left this recipient's view.
    /// </summary>
    void PruneDepartedRagdolls()
    {
        if (_ragdollPoses.Count == _ragdollCurrent.Count) return;

        _ragdollDeparted.Clear();
        foreach (var id in _ragdollPoses.Keys)
            if (!_ragdollCurrent.Contains(id)) _ragdollDeparted.Add(id);
        for (int i = 0; i < _ragdollDeparted.Count; i++)
            _ragdollPoses.Remove(_ragdollDeparted[i]);
    }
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
        _buffer.Reset(GameStateWire.MaximumBytes);
        WritePublicationClock(_buffer, view);
        _currentEntities.Clear();
        _observers.Build(view.ObservationAnchors);
        var captures = new List<GameMotionCapture>(view.Snapshot.Characters.Count);
        var withdrawals = new List<(ulong Entity, uint Generation)>();
        long capturedBytes = _buffer.Length + sizeof(int);
        _records.Clear();
        bool hasAnimationDescriptors = false;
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
                _records.Add(new(2, entity, generation, field, data, characterZone));
                _previous[key] = data;
                if (trackObject)
                    _previousObjects[key] = tracked;
            }
            else if (trackObject && !_previousObjects.ContainsKey(key))
            {
                _previousObjects[key] = tracked;
            }
        }

        foreach (var f in GameComponentSchema.ViewFields)
        {
            if (GameCollectionSchema.Ids.Contains(f.Id) || (!baseline && f.Id == 7)) continue;
            byte[] bytes = !baseline && _previousView is { } prevView && IsViewFieldUnchanged(f.Id, prevView, view)
                && _previous.TryGetValue((0, f.Id), out var priorViewBytes)
                ? priorViewBytes : f.Encode(codec, view);
            Add(0, 0, f.Id, bytes);
        }

        foreach (var f in GameComponentSchema.SnapshotFields)
        {
            if (GameCollectionSchema.Ids.Contains(f.Id)) continue;
            // Registered labels are immutable for the session; reuse their encoded bytes without altering publication cadence.
            bool staticLabels = f.Id == 1062;
            byte[] bytes;
            if (staticLabels && view.Snapshot.ModJobNames is System.Collections.Frozen.FrozenDictionary<int, string>
                && _previousObjects.TryGetValue((0, f.Id), out var prior)
                && ReferenceEquals(prior, view.Snapshot.ModJobNames) && _previous.TryGetValue((0, f.Id), out var cached))
            {
                bytes = cached;
            }
            else if (!baseline && _previousSnapshot is { } prevSnap
                && IsSnapshotFieldUnchanged(f.Id, prevSnap, _previousSnapshotEmptyLists, view.Snapshot)
                && _previous.TryGetValue((0, f.Id), out var priorSnapBytes))
            {
                bytes = priorSnapBytes;
            }
            else
            {
                bytes = f.Encode(codec, view.Snapshot);
            }

            Add(0, 0, f.Id, bytes, staticLabels ? view.Snapshot.ModJobNames : null, staticLabels);
        }

        _previousView = view;
        _previousSnapshot = view.Snapshot;
        _previousSnapshotEmptyLists = SnapshotEmptyListMask(view.Snapshot);

        ReserveCaptured(CaptureCollections(view, (kind, field, value, zone) => _records.Add(new(kind, 0, 0, field, value, zone)), measureZones));
        foreach (var c in view.Snapshot.Characters)
        {
            if (measureZones) characterZone = WorldLayout.ZoneOf(c.Position.X, c.Position.Z);
            ulong entity = entityOf(c.Id);
            if (entity == 0 || !_currentEntities.Add(entity))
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
                _records.Add(new(1, entity, generation, 0, identity, characterZone));
            }
            CaptureEffectDefinitions(entity, c, out byte[] definitionBytes, out var definitionState);
            Add(entity, generation, GameComponentSchema.EffectDefinitionsField, definitionBytes, definitionState, true);
            var meters = CaptureMeterPresentation(entity, c.Meters, out byte[] tooltipBytes, out object tooltipState);
            Add(entity, generation, GameComponentSchema.MeterTooltipsField, tooltipBytes, tooltipState, true);
            byte[] tintBytes = !spawn && _previousCharacters.TryGetValue(entity, out var prevCharForTint)
                && ReferenceEquals(prevCharForTint.Appearance, c.Appearance)
                && (c.Appearance is null || c.Appearance.IsDisplayImmutable)
                && _previous.TryGetValue((entity, GameComponentSchema.AppearanceTintsField), out var priorTints)
                ? priorTints : CharacterTintsCodec.Encode(c.Appearance?.Tints ?? []);
            Add(entity, generation, GameComponentSchema.AppearanceTintsField, tintBytes);
            var presentation = ReferenceEquals(meters, c.Meters) ? c : c with { Meters = meters };
            CharacterSnapshot? prevCharacter = !spawn && _previousCharacters.TryGetValue(entity, out var cachedChar) ? cachedChar : null;
            uint prevEmptyMask = prevCharacter is not null ? _previousCharacterEmptyLists.GetValueOrDefault(entity) : 0;
            foreach (var f in GameComponentSchema.CharacterFields)
            {
                EncodeCharacterField(f, entity, presentation, prevCharacter, prevEmptyMask, view, spawn, out byte[] fieldBytes, out object? tracked, out bool trackObject);
                Add(entity, generation, f.Id, fieldBytes, tracked, trackObject);
            }

            _previousCharacters[entity] = presentation;
            _previousCharacterEmptyLists[entity] = CharacterEmptyListMask(presentation);

            // Initial roots are reliable; ongoing roots arrive through MotionDatagramCodec/checkpoints.
            if (spawn)
            {
                byte[] rootBytes = new byte[16];
                BinaryPrimitives.WriteSingleLittleEndian(rootBytes.AsSpan(0, 4), c.Position.X);
                BinaryPrimitives.WriteSingleLittleEndian(rootBytes.AsSpan(4, 4), c.Position.Y);
                BinaryPrimitives.WriteSingleLittleEndian(rootBytes.AsSpan(8, 4), c.Position.Z);
                BinaryPrimitives.WriteSingleLittleEndian(rootBytes.AsSpan(12, 4), c.Yaw);
                Add(entity, generation, 3000, rootBytes);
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
                        _records.Add(new(9, 0, 0, 3003, definition));
                        hasAnimationDescriptors = true;
                    }
                Add(entity, generation, 3002, dynamicState);
            }
            else if (c.Animations.Count != 0)
                throw new InvalidDataException("Authority animation timeline required for animated character.");
        }

        if (_entities.Count != _currentEntities.Count)
        {
            _goneEntities.Clear();
            foreach (ulong entity in _entities.Keys)
                if (!_currentEntities.Contains(entity)) _goneEntities.Add(entity);
            for (int i = 0; i < _goneEntities.Count; i++)
            {
                ulong gone = _goneEntities[i];
                ReserveCaptured(19);
                _records.Add(new((byte)(destroyedEntities?.Contains(gone) == true ? 4 : 3), gone, _entities[gone].Generation, 0, [],
                    measureZones && _motion.TryGetValue(gone, out var oldMotion) ? WorldLayout.ZoneOf(oldMotion.Record.Position.X, oldMotion.Record.Position.Z) : null));
                withdrawals.Add((gone, _entities[gone].Generation));
                _motion.Remove(gone);
                _entities.Remove(gone);
                _motionRetired.Remove(gone);
                ForgetCharacter(gone);
            }
        }

        byte[]? emptyTerrain = baseline ? TerrainPatchPublication.Manifest([]) : null;
        byte[]? emptyMaps = baseline ? MapPatchPublication.Manifest([]) : null;
        long terrainPlaceholder = (emptyTerrain is null ? 0 : emptyTerrain.Length + 19L)
            + (emptyMaps is null ? 0 : emptyMaps.Length + 19L);
        ReserveCaptured(terrainPlaceholder);
        long recordWireBytes = 0;
        for (int i = 0; i < _records.Count; i++) recordWireBytes += 19L + _records[i].Data.Length;
        long wireBytes = _buffer.Length + sizeof(int) + terrainPlaceholder + recordWireBytes;
        long terrainBudget = Math.Min(GameStateWire.MaximumBytes - capturedBytes, GameStateWire.MaximumBulkPayloadBytes - wireBytes);
        _terrain.Begin(view.Snapshot.TerrainPatches);
        _terrain.Append(terrainBudget, _timeProvider, (kind, field, value, patch) =>
        {
            _records.Add(new(kind, 0, 0, field, value, PatchZone(patch, WorldLayout.SampleSpacing, measureZones)));
            terrainBudget -= 19L + value.Length;
        });
        _maps.Begin(view.Snapshot.MapPatches);
        if (!_terrain.Pending && terrainBudget > 0)
            _maps.Append(terrainBudget, _timeProvider, (kind, field, value, patch) =>
                _records.Add(new(kind, 0, 0, field, value, MapZone(patch, measureZones))));
        if (_terrain.Pending || _maps.Pending)
        {
            _terrainSource = view;
            if (_terrain.Pending && emptyTerrain is not null) _records.Add(new(6, 0, 0, TerrainPatchPublication.Field, emptyTerrain));
            if (_maps.Pending && emptyMaps is not null) _records.Add(new(6, 0, 0, MapPatchPublication.Field, emptyMaps));
        }

        var orderedRecords = hasAnimationDescriptors ? OrderDescriptorsFirst(_records) : _records;
        var publication = EncodePublication(revision, baseline, _buffer, orderedRecords, measureZones) with
        {
            Motion = captures.AsReadOnly(),
            WithdrawnMotion = withdrawals.AsReadOnly(),
        };
        _buffer.ReleaseIfOversized();
        return publication;
    }

    /// <summary>
    /// Moves animation descriptor definitions (kind 9) ahead of playback records while preserving relative order.
    /// </summary>
    static List<PublicationRecord> OrderDescriptorsFirst(List<PublicationRecord> source)
    {
        var ordered = new List<PublicationRecord>(source.Count);
        for (int i = 0; i < source.Count; i++)
            if (source[i].Kind == 9) ordered.Add(source[i]);
        for (int i = 0; i < source.Count; i++)
            if (source[i].Kind != 9) ordered.Add(source[i]);
        return ordered;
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
        _buffer.Reset(GameStateWire.MaximumBytes);
        WritePublicationClock(_buffer, view);
        _records.Clear();
        long budget = GameStateWire.MaximumBulkPayloadBytes - _buffer.Length - sizeof(int);
        if (_terrain.Pending)
        {
            _terrain.Append(budget, _timeProvider, (kind, field, value, patch) =>
            {
                _records.Add(new(kind, 0, 0, field, value, PatchZone(patch, WorldLayout.SampleSpacing, measureZones)));
                budget -= 19L + value.Length;
            });
        }
        if (!_terrain.Pending && _maps.Pending && budget > 0)
            _maps.Append(budget, _timeProvider, (kind, field, value, patch) =>
                _records.Add(new(kind, 0, 0, field, value, MapZone(patch, measureZones))));
        if (!_terrain.Pending && !_maps.Pending) _terrainSource = null;
        var publication = EncodePublication(revision, false, _buffer, _records, measureZones);
        _buffer.ReleaseIfOversized();
        return publication;
    }

    /// <summary>
    /// Discard this generation's schema keys without scanning other characters.
    /// </summary>
    void ForgetCharacter(ulong entity)
    {
        _previousCharacters.Remove(entity);
        _previousCharacterEmptyLists.Remove(entity);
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
    GameStatePublication EncodePublication(ulong revision, bool baseline, PublicationBuffer buffer,
        List<PublicationRecord> records, bool measureZones)
    {
        int start = buffer.Length;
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

        var result = WriteFrames(revision, baseline, buffer, records, measureZones);
        if (panels is null) return result;
        if (ordered is not null && !result.ImmediateInventory)
        {
            foreach (int index in ordered)
            {
                var record = records[index];
                records[index] = record with { Data = _previous[(record.Entity, record.Field)] };
            }
            buffer.Truncate(start);
            result = WriteFrames(revision, baseline, buffer, records, measureZones);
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
    GameStatePublication WriteFrames(ulong revision, bool baseline, PublicationBuffer buffer,
        List<PublicationRecord> records, bool measureZones)
    {
        var totals = new Dictionary<ushort, long>();
        var zoned = measureZones ? new Dictionary<GameComponentZone, long>() : null;
        (ulong Entity, ushort Field, int Bytes) largest = default;
        buffer.WriteInt32(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            buffer.WriteByte(r.Kind);
            buffer.WriteUInt64(r.Entity);
            buffer.WriteUInt32(r.Generation);
            buffer.WriteUInt16(r.Field);
            buffer.WriteLengthPrefixed(r.Data);
            if (measureZones && r.Entity != 0 && r.Data.Length + 19 > largest.Bytes)
                largest = (r.Entity, r.Field, r.Data.Length + 19);
            CountComponent(totals, zoned, r.Field, r.Data.Length, r.Zone);
        }

        if (buffer.Length > GameStateWire.MaximumBytes)
            throw new InvalidDataException("Game publication exceeds bulk bound.");
        bool compact = !baseline && buffer.Length is > GameStateWire.FrameBytes - GameStateWire.HeaderBytes and <= 64 * 1024
            && GameStatePublication.InventoryChanged(totals);
        return new(revision, baseline, GameStateWire.Split(sessionEpoch, viewEpoch, revision, baseline, buffer.WrittenSpan, compact))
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

    void EncodeCharacterField(GameComponentSchema.Field<CharacterSnapshot> f, ulong entity, CharacterSnapshot c,
        CharacterSnapshot? prevCharacter, uint prevEmptyMask, PlayerWorldView view, bool spawn, out byte[] data, out object? tracked, out bool trackObject)
    {
        var key = (entity, f.Id);
        byte[]? priorBytes = null;
        bool hasPrior = !spawn && _previous.TryGetValue(key, out priorBytes);
        object? priorObj = null;
        bool hasPriorObj = hasPrior && _previousObjects.TryGetValue(key, out priorObj);
        switch (f.Id)
        {
            case 2005:
                trackObject = true;
                if (hasPriorObj && ReferenceEquals(priorObj, c.Appearance) && (c.Appearance is null || c.Appearance.IsDisplayImmutable))
                {
                    data = priorBytes!;
                    tracked = priorObj;
                    return;
                }

                if (c.Appearance is { IsDisplayImmutable: true } immutableLook)
                {
                    data = SharedAppearances.GetOrCreateValue(codec)
                        .GetValue(immutableLook, look => CharacterTintsCodec.EncodeAppearance(codec, look));
                    tracked = immutableLook;
                    return;
                }

                data = f.Encode(codec, c);
                tracked = c.Appearance;
                return;
            case 2006:
                trackObject = true;
                if (hasPriorObj && ((priorObj is null && c.Build is null) || (priorObj is BodyBuild oldBuild && c.Build is { } curBuild && GameComponentEquivalence.SameBuild(oldBuild, curBuild))))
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
                if (hasPriorObj && RagdollPoseCodec.Same(priorObj as BonePose, c.Ragdoll))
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
                if (hasPriorObj && ((priorObj is null && c.Body is null) || (priorObj is BodyStatus oldBody && c.Body is { } curBody && GameComponentEquivalence.SameBody(oldBody, curBody, detailed))))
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
                if (hasPriorObj && priorObj is TrackedHealthParts oldHealth && GameComponentEquivalence.SameHealthParts(oldHealth.Parts, oldHealth.KoPoint, c.HealthParts, curKo))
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
                if (hasPriorObj && priorObj is TrackedBounties oldBounties && GameComponentEquivalence.SameBounties((oldBounties.BaseGameHours, oldBounties.Values), c.Bounties, view.GameHours))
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
                if (hasPriorObj && GameComponentEquivalence.SameHud(priorObj as HudView, c.Hud))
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
                if (hasPriorObj && GameComponentEquivalence.SameItemGrid(priorObj as InventoryView, c.ItemGrid))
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
                if (hasPriorObj && GameComponentEquivalence.SamePrison(oldPrison, c.Prison, view.GameHours))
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
                if (hasPriorObj && GameComponentEquivalence.SameLean(priorObj as System.Numerics.Quaternion?, c.Lean))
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
                if (hasPriorObj && priorObj is IReadOnlyList<MeterReading?> oldMeters && GameComponentEquivalence.SameMeters(oldMeters, c.Meters))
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
                if (hasPriorObj && priorObj is IReadOnlyList<float> oldSkills && GameComponentEquivalence.SameModSkills(oldSkills, c.ModSkills))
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
                if (hasPriorObj && priorObj is StatusEffectPresentationCodec.Times oldEffects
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
                if (hasPrior && prevCharacter is not null && IsCharacterFieldUnchanged(f.Id, prevCharacter, prevEmptyMask, c))
                {
                    data = priorBytes!;
                    return;
                }

                data = f.Encode(codec, c);
                return;
        }
    }

    /// <summary>
    /// Exact bit-pattern float comparison so signed zeros and NaNs never alias.
    /// </summary>
    static bool SameFloat(float left, float right) => BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits(right);

    /// <summary>
    /// Exact bit-pattern nullable float comparison.
    /// </summary>
    static bool SameNullableFloat(float? left, float? right) => left.HasValue == right.HasValue
        && (!left.HasValue || SameFloat(left.Value, right!.Value));

    /// <summary>
    /// Exact bit-pattern <see cref="Vector3"/> comparison.
    /// </summary>
    static bool SameVector3(Vector3 left, Vector3 right) =>
        SameFloat(left.X, right.X) && SameFloat(left.Y, right.Y) && SameFloat(left.Z, right.Z);

    /// <summary>
    /// Exact bit-pattern nullable <see cref="Vector3"/> comparison.
    /// </summary>
    static bool SameNullableVector3(Vector3? left, Vector3? right) => left.HasValue == right.HasValue
        && (!left.HasValue || SameVector3(left.Value, right!.Value));

    /// <summary>
    /// Records which character list fields were empty so in-place list mutations in tests cannot spoof equality.
    /// </summary>
    static uint CharacterEmptyListMask(CharacterSnapshot c)
    {
        uint mask = 0;
        if (c.StuckBolts.Count == 0) mask |= 1u << 0;
        if (c.Jobs.Count == 0) mask |= 1u << 1;
        if (c.Path.Count == 0) mask |= 1u << 2;
        if (c.AllSkills.Count == 0) mask |= 1u << 3;
        if (c.SkillXpMultipliers.Count == 0) mask |= 1u << 4;
        if (c.ClosedSlots.Count == 0) mask |= 1u << 5;
        if (c.Watchers.Count == 0) mask |= 1u << 6;
        if (c.BoneMeshes.Count == 0) mask |= 1u << 7;
        return mask;
    }

    /// <summary>
    /// Zero-allocation exact equality check for immutable scalar, string, null and empty-list character fields.
    /// </summary>
    static bool IsCharacterFieldUnchanged(ushort fieldId, CharacterSnapshot prev, uint prevEmptyMask, CharacterSnapshot cur) => fieldId switch
    {
        2001 => prev.Faction == cur.Faction,
        2002 => prev.SquadId == cur.SquadId,
        2003 => prev.IsPlayer == cur.IsPlayer,
        2004 => prev.Controller == cur.Controller,
        2007 => string.Equals(prev.Name, cur.Name, StringComparison.Ordinal),
        2008 => string.Equals(prev.RecordId, cur.RecordId, StringComparison.Ordinal),
        2009 => SameFloat(prev.Scale, cur.Scale),
        2010 => SameFloat(prev.DrawDistanceScale, cur.DrawDistanceScale),
        2011 => prev.PortraitSerial == cur.PortraitSerial,
        2012 => prev.WeaponDrawn == cur.WeaponDrawn,
        2013 => prev.RangedDrawn == cur.RangedDrawn,
        2014 => prev.BackDrawn == cur.BackDrawn,
        2015 => (prevEmptyMask & (1u << 0)) != 0 && cur.StuckBolts.Count == 0,
        2017 => prev.LimbBits == cur.LimbBits,
        2018 => prev.BloodAmounts == cur.BloodAmounts,
        2019 => string.Equals(prev.HeldTool, cur.HeldTool, StringComparison.Ordinal),
        2020 => string.Equals(prev.Mouth, cur.Mouth, StringComparison.Ordinal),
        2021 => SameVector3(prev.MouthTone, cur.MouthTone),
        2022 => prev.HasFlies == cur.HasFlies,
        2023 => prev.CrossbowShots == cur.CrossbowShots,
        2024 => SameVector3(prev.Knockdown, cur.Knockdown),
        2025 => prev.CarriedBy == cur.CarriedBy,
        2026 => prev.Carry is null && cur.Carry is null,
        2027 => prev.Carrying == cur.Carrying,
        2028 => prev.WorkEvents is null && cur.WorkEvents is null,
        2029 => prev.Task == cur.Task,
        2030 => prev.PickingLock == cur.PickingLock,
        2031 => prev.WorkingShackles == cur.WorkingShackles,
        2032 => prev.InBed == cur.InBed,
        2033 => prev.StayingLow == cur.StayingLow,
        2034 => prev.InCombat == cur.InCombat,
        2035 => prev.CombatMode == cur.CombatMode,
        2036 => string.Equals(prev.Activity, cur.Activity, StringComparison.Ordinal),
        2037 => prev.Turret is null && cur.Turret is null,
        2041 => prev.Asleep == cur.Asleep,
        2042 => prev.Down == cur.Down,
        2043 => prev.Conscious == cur.Conscious,
        2044 => prev.Standing == cur.Standing,
        2045 => prev.Slave is null && cur.Slave is null,
        2046 => prev.Disguise is null && cur.Disguise is null,
        2047 => prev.Status is null && cur.Status is null,
        2049 => prev.Imprisoned == cur.Imprisoned,
        2050 => prev.CageOpen == cur.CageOpen,
        2051 => prev.Shackled == cur.Shackled,
        2052 => prev.ShacklesLocked == cur.ShacklesLocked,
        2053 => prev.WeatherNotice == cur.WeatherNotice,
        2054 => SameFloat(prev.WeatherNoticeProtection, cur.WeatherNoticeProtection),
        2055 => prev.WantsToTalk == cur.WantsToTalk,
        2056 => prev.IsTrader == cur.IsTrader,
        2057 => prev.IsDiplomat == cur.IsDiplomat,
        2058 => prev.Selected == cur.Selected,
        2059 => prev.Inspected == cur.Inspected,
        2060 => prev.Orders == cur.Orders,
        2061 => prev.RunSpeed == cur.RunSpeed,
        2062 => (prevEmptyMask & (1u << 1)) != 0 && cur.Jobs.Count == 0,
        2063 => prev.JobsRevision == cur.JobsRevision,
        2064 => (prevEmptyMask & (1u << 2)) != 0 && cur.Path.Count == 0,
        2065 => prev.PathExact == cur.PathExact,
        2066 => prev.Skills is null && cur.Skills is null,
        2067 => (prevEmptyMask & (1u << 3)) != 0 && cur.AllSkills.Count == 0,
        2068 => (prevEmptyMask & (1u << 4)) != 0 && cur.SkillXpMultipliers.Count == 0,
        2069 => (prevEmptyMask & (1u << 5)) != 0 && cur.ClosedSlots.Count == 0,
        2072 => prev.FightsPlayer == cur.FightsPlayer,
        2073 => prev.NoLootGuilt == cur.NoLootGuilt,
        2075 => prev.CanBeShackled == cur.CanBeShackled,
        2076 => prev.CarriesShackles == cur.CarriesShackles,
        2077 => prev.Decision is null && cur.Decision is null,
        2078 => prev.Stealth == cur.Stealth,
        2079 => SameFloat(prev.Light, cur.Light),
        2080 => prev.Bar is null && cur.Bar is null,
        2081 => SameNullableFloat(prev.StealthKoChance, cur.StealthKoChance),
        2082 => prev.CanStealthKo == cur.CanStealthKo,
        2083 => SameNullableFloat(prev.KidnapChance, cur.KidnapChance),
        2084 => SameFloat(prev.LockpickSkill, cur.LockpickSkill),
        2085 => prev.Animal == cur.Animal,
        2086 => prev.HostileToPlayer == cur.HostileToPlayer,
        2087 => prev.CanOpenInventory == cur.CanOpenInventory,
        2089 => prev.RangedLine is null && cur.RangedLine is null,
        2090 => SameNullableFloat(prev.BedRecoveryRate, cur.BedRecoveryRate),
        2091 => prev.InPlayerBuilding == cur.InPlayerBuilding,
        2092 => (prevEmptyMask & (1u << 6)) != 0 && cur.Watchers.Count == 0,
        2093 => prev.FirstSelected == cur.FirstSelected,
        2094 => prev.KidnapVictim == cur.KidnapVictim,
        2096 => prev.Anchor is null && cur.Anchor is null,
        2099 => (prevEmptyMask & (1u << 7)) != 0 && cur.BoneMeshes.Count == 0,
        2101 => SameNullableVector3(prev.LookAt, cur.LookAt),
        2104 => prev.LastingId == cur.LastingId,
        2105 => SameFloat(prev.TagHeight, cur.TagHeight),
        2107 => prev.Engineering == cur.Engineering,
        2108 => prev.Attacking == cur.Attacking,
        2109 => prev.HasMedkit == cur.HasMedkit,
        2110 => prev.HasSplintKit == cur.HasSplintKit,
        2111 => prev.ShacklesOpen == cur.ShacklesOpen,
        2112 => prev.ShackleLevel == cur.ShackleLevel,
        2113 => prev.ModOpensInventory == cur.ModOpensInventory,
        2114 => prev.HeldBy == cur.HeldBy,
        2115 => prev.Threatened == cur.Threatened,
        _ => false,
    };

    /// <summary>
    /// Zero-allocation exact equality check for unchanged global view fields.
    /// </summary>
    static bool IsViewFieldUnchanged(ushort fieldId, PlayerWorldView prev, PlayerWorldView cur) => fieldId switch
    {
        3 => prev.ActiveFaction == cur.ActiveFaction,
        6 => prev.Prospected is null && cur.Prospected is null,
        8 => ReferenceEquals(prev.Messages, cur.Messages) && ReferenceEquals(cur.Messages, PlayerMessageBatch.Empty),
        10 => (prev.WeatherEffects is null && cur.WeatherEffects is null)
            || (ReferenceEquals(prev.WeatherEffects, cur.WeatherEffects)
                && ReferenceEquals(cur.WeatherEffects, Meitou.Data.Particles.WeatherEffectFrame.Empty)),
        _ => false,
    };

    /// <summary>
    /// Records which global snapshot collection fields were empty on the last capture.
    /// </summary>
    static ulong SnapshotEmptyListMask(WorldSnapshot s)
    {
        ulong mask = 0;
        if (s.FoliageOwnedTowns.Count == 0) mask |= 1UL << 0;
        if (s.NestBuildings.Count == 0) mask |= 1UL << 1;
        if (s.NestMeshes.Count == 0) mask |= 1UL << 2;
        if (s.Ruins.Count == 0) mask |= 1UL << 3;
        if (s.EmptiedHouses.Count == 0) mask |= 1UL << 4;
        if (s.Dummies.Count == 0) mask |= 1UL << 5;
        if (s.DoorPicks.Count == 0) mask |= 1UL << 6;
        if (s.Doors.Count == 0) mask |= 1UL << 7;
        if (s.DoorGroupRevisions.Count == 0) mask |= 1UL << 8;
        if (s.Verbs.Count == 0) mask |= 1UL << 9;
        if (s.Towns.Count == 0) mask |= 1UL << 10;
        if (s.Camps.Count == 0) mask |= 1UL << 11;
        if (s.KnownFactions.Count == 0) mask |= 1UL << 12;
        if (s.Outposts.Count == 0) mask |= 1UL << 13;
        if (s.UnlockedBuildings.Count == 0) mask |= 1UL << 14;
        if (s.OwnedTownBuildings.Count == 0) mask |= 1UL << 15;
        if (s.Machines.Count == 0) mask |= 1UL << 16;
        if (s.Crafts.Count == 0) mask |= 1UL << 17;
        if (s.Smiths.Count == 0) mask |= 1UL << 18;
        if (s.Projectiles.Count == 0) mask |= 1UL << 19;
        if (s.Speech.Count == 0) mask |= 1UL << 20;
        if (s.MapSquads.Count == 0) mask |= 1UL << 21;
        if (s.WorkSites.Count == 0) mask |= 1UL << 22;
        if (s.FoliageOutposts.Count == 0) mask |= 1UL << 23;
        if (s.IndependentSquads.Count == 0) mask |= 1UL << 24;
        if (s.ModJobOffers.Count == 0) mask |= 1UL << 25;
        if (s.ModViews.Count == 0) mask |= 1UL << 26;
        if (s.TheftContainers.Count == 0) mask |= 1UL << 27;
        return mask;
    }

    /// <summary>
    /// Zero-allocation exact equality check for unchanged scalar, null and empty-collection snapshot fields.
    /// </summary>
    static bool IsSnapshotFieldUnchanged(ushort fieldId, WorldSnapshot prev, ulong prevEmptyMask, WorldSnapshot cur) => fieldId switch
    {
        1001 => (prevEmptyMask & (1UL << 0)) != 0 && cur.FoliageOwnedTowns.Count == 0,
        1003 => prev.BuildingsRevision == cur.BuildingsRevision,
        1004 => (prevEmptyMask & (1UL << 1)) != 0 && cur.NestBuildings.Count == 0,
        1005 => (prevEmptyMask & (1UL << 2)) != 0 && cur.NestMeshes.Count == 0,
        1006 => prev.NestBuildingsRevision == cur.NestBuildingsRevision,
        1007 => (prevEmptyMask & (1UL << 3)) != 0 && cur.Ruins.Count == 0,
        1008 => prev.RuinsRevision == cur.RuinsRevision,
        1009 => (prevEmptyMask & (1UL << 4)) != 0 && cur.EmptiedHouses.Count == 0,
        1010 => prev.EmptiedHousesRevision == cur.EmptiedHousesRevision,
        1012 => prev.GroundItemsRevision == cur.GroundItemsRevision,
        1015 => (prevEmptyMask & (1UL << 5)) != 0 && cur.Dummies.Count == 0,
        1018 => (prevEmptyMask & (1UL << 6)) != 0 && cur.DoorPicks.Count == 0,
        1019 => (prevEmptyMask & (1UL << 7)) != 0 && cur.Doors.Count == 0,
        1020 => (prevEmptyMask & (1UL << 8)) != 0 && cur.DoorGroupRevisions.Count == 0,
        1021 => prev.VerbLead == cur.VerbLead,
        1022 => (prevEmptyMask & (1UL << 9)) != 0 && cur.Verbs.Count == 0,
        1023 => prev.ArrivalSerial == cur.ArrivalSerial,
        1024 => prev.ArrivalForget == cur.ArrivalForget,
        1025 => prev.Trade is null && cur.Trade is null,
        1026 => prev.Conversation is null && cur.Conversation is null,
        1027 => prev.CharacterTrade is null && cur.CharacterTrade is null,
        1028 => prev.DialogueRequest is null && cur.DialogueRequest is null,
        1029 => prev.OpenLoot == cur.OpenLoot,
        1030 => prev.LootOpener == cur.LootOpener,
        1031 => prev.LootSessionId == cur.LootSessionId,
        1032 => prev.Held is null && cur.Held is null,
        1033 => prev.HeldSerial == cur.HeldSerial,
        1034 => prev.PlayerTrade is null && cur.PlayerTrade is null,
        1035 => prev.InspectedBuilding is null && cur.InspectedBuilding is null,
        1036 => prev.InspectedRichness is null && cur.InspectedRichness is null,
        1037 => prev.InspectedTurret is null && cur.InspectedTurret is null,
        1038 => (prevEmptyMask & (1UL << 10)) != 0 && cur.Towns.Count == 0,
        1039 => (prevEmptyMask & (1UL << 11)) != 0 && cur.Camps.Count == 0,
        1040 => (prevEmptyMask & (1UL << 12)) != 0 && cur.KnownFactions.Count == 0,
        1044 => prev.ActiveSquad == cur.ActiveSquad,
        1045 => (prevEmptyMask & (1UL << 13)) != 0 && cur.Outposts.Count == 0,
        1046 => (prevEmptyMask & (1UL << 14)) != 0 && cur.UnlockedBuildings.Count == 0,
        1047 => (prevEmptyMask & (1UL << 15)) != 0 && cur.OwnedTownBuildings.Count == 0,
        1048 => (prevEmptyMask & (1UL << 16)) != 0 && cur.Machines.Count == 0,
        1049 => prev.MachinesVersion == cur.MachinesVersion,
        1051 => (prevEmptyMask & (1UL << 17)) != 0 && cur.Crafts.Count == 0,
        1052 => (prevEmptyMask & (1UL << 18)) != 0 && cur.Smiths.Count == 0,
        1053 => (prevEmptyMask & (1UL << 19)) != 0 && cur.Projectiles.Count == 0,
        1054 => (prevEmptyMask & (1UL << 20)) != 0 && cur.Speech.Count == 0,
        1055 => prev.ContainerOpener == cur.ContainerOpener,
        1056 => (prevEmptyMask & (1UL << 21)) != 0 && cur.MapSquads.Count == 0,
        1057 => (prevEmptyMask & (1UL << 22)) != 0 && cur.WorkSites.Count == 0,
        1058 => (prevEmptyMask & (1UL << 23)) != 0 && cur.FoliageOutposts.Count == 0,
        1059 => prev.InspectedLevelPower is null && cur.InspectedLevelPower is null,
        1060 => (prevEmptyMask & (1UL << 24)) != 0 && cur.IndependentSquads.Count == 0,
        1061 => prev.InventoriesClosed == cur.InventoriesClosed,
        1063 => prev.FactionHeads == cur.FactionHeads,
        1064 => prev.CappedHeads == cur.CappedHeads,
        1065 => prev.InspectedTownMachine is null && cur.InspectedTownMachine is null,
        1066 => string.Equals(prev.InspectedOwnMachine, cur.InspectedOwnMachine, StringComparison.Ordinal),
        1067 => (prevEmptyMask & (1UL << 25)) != 0 && cur.ModJobOffers.Count == 0,
        1070 => prev.MaxFactionSize == cur.MaxFactionSize,
        1071 => prev.MaxSquadSize == cur.MaxSquadSize,
        1072 => prev.MaxSquads == cur.MaxSquads,
        1074 => (prevEmptyMask & (1UL << 26)) != 0 && cur.ModViews.Count == 0,
        1076 => prev.CameraCut == cur.CameraCut,
        1081 => string.Equals(prev.OpenContainer, cur.OpenContainer, StringComparison.Ordinal),
        1082 => prev.ContainerOpenings == cur.ContainerOpenings,
        1083 => (prevEmptyMask & (1UL << 27)) != 0 && cur.TheftContainers.Count == 0,
        _ => false,
    };

    /// <summary>
    /// Reusable bounded binary buffer for serializing publications without per-tick <see cref="MemoryStream"/> or <c>ToArray()</c> churn.
    /// </summary>
    internal sealed class PublicationBuffer
    {
        /// <summary>
        /// Backing byte array, grown up to <see cref="_maximum"/> and shrunk back to 4 KiB after oversized baselines.
        /// </summary>
        byte[] _buffer = new byte[4096];

        /// <summary>
        /// Number of bytes written into <see cref="_buffer"/>.
        /// </summary>
        int _length;

        /// <summary>
        /// Maximum permitted payload length for the current publication.
        /// </summary>
        int _maximum;

        /// <summary>
        /// Current number of written bytes.
        /// </summary>
        internal int Length => _length;

        /// <summary>
        /// Span of bytes written so far.
        /// </summary>
        internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

        /// <summary>
        /// Resets the write position and enforces <paramref name="maximumBytes"/> for the next publication.
        /// </summary>
        internal void Reset(int maximumBytes)
        {
            _length = 0;
            _maximum = maximumBytes;
        }

        /// <summary>
        /// Rewinds the buffer to an earlier offset when rewriting panel records.
        /// </summary>
        internal void Truncate(int length) => _length = length;

        /// <summary>
        /// Releases an unusually large buffer after a big baseline so idle peers do not retain multi-megabyte arrays.
        /// </summary>
        internal void ReleaseIfOversized()
        {
            _length = 0;
            if (_buffer.Length > 256 * 1024) _buffer = new byte[4096];
        }

        /// <summary>
        /// Ensures capacity for <paramref name="extra"/> additional bytes without exceeding <see cref="_maximum"/>.
        /// </summary>
        void Ensure(int extra)
        {
            if (extra < 0 || extra > _maximum - _length)
                throw new InvalidDataException("Encoded state exceeds its byte limit.");
            int needed = _length + extra;
            if (needed <= _buffer.Length) return;

            int next = _buffer.Length;
            while (next < needed) next = next > _maximum / 2 ? _maximum : next * 2;
            Array.Resize(ref _buffer, next);
        }

        /// <summary>
        /// Appends a single byte.
        /// </summary>
        internal void WriteByte(byte value)
        {
            Ensure(1);
            _buffer[_length++] = value;
        }

        /// <summary>
        /// Appends a little-endian 16-bit unsigned integer.
        /// </summary>
        internal void WriteUInt16(ushort value)
        {
            Ensure(2);
            BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_length, 2), value);
            _length += 2;
        }

        /// <summary>
        /// Appends a little-endian 32-bit signed integer.
        /// </summary>
        internal void WriteInt32(int value)
        {
            Ensure(4);
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_length, 4), value);
            _length += 4;
        }

        /// <summary>
        /// Appends a little-endian 32-bit unsigned integer.
        /// </summary>
        internal void WriteUInt32(uint value)
        {
            Ensure(4);
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length, 4), value);
            _length += 4;
        }

        /// <summary>
        /// Appends a little-endian 64-bit signed integer.
        /// </summary>
        internal void WriteInt64(long value)
        {
            Ensure(8);
            BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_length, 8), value);
            _length += 8;
        }

        /// <summary>
        /// Appends a little-endian 64-bit unsigned integer.
        /// </summary>
        internal void WriteUInt64(ulong value)
        {
            Ensure(8);
            BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_length, 8), value);
            _length += 8;
        }

        /// <summary>
        /// Appends a little-endian IEEE 754 single-precision float.
        /// </summary>
        internal void WriteSingle(float value)
        {
            Ensure(4);
            BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(_length, 4), value);
            _length += 4;
        }

        /// <summary>
        /// Appends a little-endian IEEE 754 double-precision float.
        /// </summary>
        internal void WriteDouble(double value)
        {
            Ensure(8);
            BinaryPrimitives.WriteDoubleLittleEndian(_buffer.AsSpan(_length, 8), value);
            _length += 8;
        }

        /// <summary>
        /// Appends a 16-byte <see cref="Guid"/> without allocating an intermediate array.
        /// </summary>
        internal void WriteGuid(Guid value)
        {
            Ensure(16);
            value.TryWriteBytes(_buffer.AsSpan(_length, 16));
            _length += 16;
        }

        /// <summary>
        /// Appends a length-prefixed byte array matching <see cref="GameStateReplica.ReadValue"/>.
        /// </summary>
        internal void WriteLengthPrefixed(ReadOnlySpan<byte> data)
        {
            Ensure(4 + data.Length);
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_length, 4), data.Length);
            data.CopyTo(_buffer.AsSpan(_length + 4, data.Length));
            _length += 4 + data.Length;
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
        _currentEntities.Clear();
        _observers.Build(view.ObservationAnchors);
        var captures = new List<GameMotionCapture>(view.Snapshot.Characters.Count);
        var withdrawals = new List<(ulong Entity, uint Generation)>();
        foreach (var character in view.Snapshot.Characters)
        {
            ulong entity = entityOf(character.Id);
            if (entity == 0 || !_currentEntities.Add(entity))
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

        // Captures are a subset of active roots. An unannounced arrival cannot offset a departure.
        if (_motion.Count != captures.Count)
        {
            foreach (var gone in _entities)
            {
                if (_currentEntities.Contains(gone.Key) || _motionRetired.Contains(gone.Key)) continue;
                withdrawals.Add((gone.Key, gone.Value.Generation));
                _motionRetired.Add(gone.Key);
                _motion.Remove(gone.Key);
            }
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
    internal static IReadOnlyList<byte[]> Split(ulong session, ulong view, ulong sequence, bool baseline, byte[] payload, bool compress = false) =>
        Split(session, view, sequence, baseline, payload.AsSpan(), compress);

    internal static IReadOnlyList<byte[]> Split(ulong session, ulong view, ulong sequence, bool baseline, ReadOnlySpan<byte> payload, bool compress = false)
    {
        byte flags = (byte)(baseline ? 1 : 0);
        if (compress && payload.Length >= 1024)
        {
            byte[] copy = payload.ToArray();
            byte[] encoded = AbsolutePayloadCompression.Encode(copy, quality: 6);
            if (!ReferenceEquals(encoded, copy)) flags |= 2;
            payload = encoded;
        }

        int capacity = FrameBytes - HeaderBytes;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(payload, hash);
        int frameCount = (payload.Length + capacity - 1) / capacity;
        var result = new byte[frameCount][];
        int index = 0;
        for (int offset = 0; offset < payload.Length; offset += capacity)
        {
            int count = Math.Min(capacity, payload.Length - offset);
            byte[] frame = new byte[HeaderBytes + count];
            "MGC1"u8.CopyTo(frame);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 21);
            frame[6] = flags;
            frame[7] = 0;
            BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8, 8), session);
            BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(16, 8), view);
            BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(24, 8), sequence);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(32, 4), payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(36, 4), offset);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(40, 4), count);
            hash.CopyTo(frame.AsSpan(44, 32));
            payload.Slice(offset, count).CopyTo(frame.AsSpan(HeaderBytes, count));
            result[index++] = frame;
        }

        return result;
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
            if (!frame[..4].SequenceEqual("MGC1"u8) || BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(4, 2)) != 21)
                throw new InvalidDataException("Unknown game frame.");
            byte flags = frame[6], reserved = frame[7];
            if ((flags & ~3) != 0 || reserved != 0)
                throw new InvalidDataException("Unknown game frame flags.");
            ulong session = BinaryPrimitives.ReadUInt64LittleEndian(frame.Slice(8, 8));
            ulong epoch = BinaryPrimitives.ReadUInt64LittleEndian(frame.Slice(16, 8));
            sequence = BinaryPrimitives.ReadUInt64LittleEndian(frame.Slice(24, 8));
            int length = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(32, 4));
            int offset = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(36, 4));
            int count = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(40, 4));
            ReadOnlySpan<byte> hash = frame.Slice(44, 32);
            if (session != sessionEpoch || epoch != viewEpoch)
                return false;
            bool validLength = length > 0 && length <= GameStateWire.MaximumBytes;
            bool validSlice = count > 0 && offset >= 0 && offset <= length - count;
            if (sequence == 0 || !validLength || !validSlice)
                throw new InvalidDataException("Invalid game frame bounds.");
            if (frame.Length - GameStateWire.HeaderBytes != count)
                throw new InvalidDataException("Invalid game frame bounds.");
            baseline = (flags & 1) != 0;
            compressed = (flags & 2) != 0;
            if (offset == 0)
            {
                if (_buffer is not null)
                    throw new InvalidDataException("Concurrent game publications exceed staging bound.");
                _buffer = new byte[length];
                _digest = hash.ToArray();
                _sequence = sequence;
                _baseline = baseline;
                _compressed = compressed;
                _offset = 0;
            }
            bool sameHeader = _buffer is not null && _sequence == sequence && _buffer.Length == length;
            bool sameFlags = _baseline == baseline && _compressed == compressed;
            bool sameSlice = _offset == offset && hash.SequenceEqual(_digest);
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
            var position = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(value.AsSpan(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(value.AsSpan(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(value.AsSpan(8, 4)));
            float yaw = BinaryPrimitives.ReadSingleLittleEndian(value.AsSpan(12, 4));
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
