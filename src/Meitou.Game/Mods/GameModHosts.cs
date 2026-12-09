using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.World;
using Meitou.Game.Audio;
using Meitou.Game.Rendering.Objects;
using Meitou.Simulation.Navigation;

namespace Meitou.Modding;

/// <summary>
/// The code mods' moving meshes on the graphical host (<see cref="ModMeshes"/>): through the object renderer's moving meshes, or as loose pieces
/// where the world's objects are not drawn by it. Host thread.
/// </summary>
sealed class GameModMeshHost : IModMeshHost
{
    /// <summary>
    /// The host drawing them (set when the mods' frames first run; null before: nothing is drawn).
    /// </summary>
    internal Game.GameHost? Host { get; set; }

    /// <summary>
    /// A key's meshes as made: what they were made from and the placed meshes, with a building's joints apart.
    /// </summary>
    sealed record Made(string Source, PlacedMesh[] Meshes, IReadOnlyList<TurnJoint>?[] Joints);

    /// <summary>
    /// Each key's meshes as last made.
    /// </summary>
    readonly Dictionary<string, Made> _made = new(StringComparer.Ordinal);
    /// <summary>
    /// The keys drawn this frame.
    /// </summary>
    readonly HashSet<string> _drawn = new(StringComparer.Ordinal);
    /// <summary>
    /// The keys drawn last frame.
    /// </summary>
    readonly HashSet<string> _before = new(StringComparer.Ordinal);
    /// <summary>
    /// The loose pieces' ids by key and part, kept for their motion.
    /// </summary>
    readonly Dictionary<(string Key, int Part), long> _ids = [];
    /// <summary>
    /// This draw's transforms, reused.
    /// </summary>
    readonly List<Matrix4x4> _transforms = [];

    /// <inheritdoc/>
    public void Draw(string key, IReadOnlyList<ModMesh> meshes, Vector3? tint, Meitou.Simulation.Carriers.CarrierId? carrier = null)
    {
        string source = string.Join('|', meshes.Select(m => m.Mesh));
        if (Host is null) return;
        if (!_made.TryGetValue(key, out var made) || made.Source != source) _made[key] = made = Plain(key, meshes);

        _transforms.Clear();
        foreach (var m in meshes) _transforms.Add(m.Transform);

        Show(key, made, tint is { } colour ? FarmPlants.PackTint(colour) : 0, carrier);
    }

    /// <inheritdoc/>
    public bool DrawBuilding(string key, string record, Matrix4x4 transform, string? turret, Meitou.Simulation.Carriers.CarrierId? carrier = null)
    {
        if (Host is not { } host) return false;
        if (!_made.TryGetValue(key, out var made) || made.Source != record)
        {
            if (Building(host, key, record) is not { } built) return false;

            _made[key] = made = built;
        }

        var poses = host.Gpu?.Objects?.Joints.Turrets;
        var pose = turret is not null && poses is not null && poses.TryGetValue(turret, out var found) ? found : null;
        _transforms.Clear();
        for (int i = 0; i < made.Meshes.Length; i++) _transforms.Add(Turned(made.Meshes[i].Transform, made.Joints[i], pose) * transform);

        Show(key, made, 0, carrier);
        return true;
    }

    /// <inheritdoc/>
    public void EndFrame()
    {
        if (_drawn.Count == 0 && _before.Count == 0 || Host is not { } host) return;

        host.Gpu.Objects?.Moving.Keep(_drawn);
        foreach (var key in _before)
        {
            if (_drawn.Contains(key)) continue;

            _made.Remove(key);
            foreach (var part in _ids.Keys.Where(k => k.Key == key).ToArray()) _ids.Remove(part);
        }

        _before.Clear();
        _before.UnionWith(_drawn);
        _drawn.Clear();
    }

    /// <inheritdoc/>
    public string? GroundEffectAt(Vector3 at) => Host?.Splashes.GroundEffectAt(at);

    /// <summary>
    /// Shows a key's meshes at this draw's transforms: as moving meshes, else as loose pieces.
    /// </summary>
    void Show(string key, Made made, float tint, Meitou.Simulation.Carriers.CarrierId? carrier)
    {
        _drawn.Add(key);
        var host = Host!;
        if (host.Gpu?.Objects is { } objects)
        {
            objects.Moving.Set(key, made.Meshes, _transforms, carrier);
            objects.Moving.Tint(key, tint);
        }
        else if (host.Gpu?.Debris is { } debris && !(carrier is { } on && host.Interiors.Carriers.Hides(on)))
        {
            Loose(host, key, made, debris);
        }
    }

    /// <summary>
    /// The meshes as loose pieces (no object renderer): each at its centre, uniformly scaled by its transform's x and stretched along its z.
    /// </summary>
    void Loose(Game.GameHost host, string key, Made made, DebrisRenderer debris)
    {
        for (int i = 0; i < made.Meshes.Length; i++)
        {
            var mesh = made.Meshes[i].MeshPath;
            if (debris.Centre(mesh) is not { } centre || !Matrix4x4.Decompose(_transforms[i], out var scale, out var turn, out var at)) continue;

            var middle = at + Vector3.Transform(centre * scale, turn);
            float stretch = scale.X > 1e-6f ? scale.Z / scale.X : 1;
            host.Gpu.DebrisPieces.Add(new DebrisPiece(made.Meshes[i].MeshPath, scale.X, turn, middle, stretch, Id: Id(key, i)));
        }
    }

    /// <summary>
    /// A loose piece's lasting id.
    /// </summary>
    long Id(string key, int part)
    {
        if (!_ids.TryGetValue((key, part), out long id)) _ids[(key, part)] = id = DebrisPiece.NewId();

        return id;
    }

    /// <summary>
    /// Plain meshes as placed meshes: each its own item record (no data file holds it), drawn moving.
    /// </summary>
    static Made Plain(string key, IReadOnlyList<ModMesh> meshes)
    {
        var placed = new PlacedMesh[meshes.Count];
        for (int i = 0; i < placed.Length; i++)
        {
            var record = GameRecord.Synthetic("mod-mesh:" + meshes[i].Mesh, FcsRecordType.Item, meshes[i].Mesh);
            placed[i] = new PlacedMesh(meshes[i].Mesh, Matrix4x4.Identity, record, record, key + "." + i, PlacedKind.Item) { Moving = true };
        }

        return new Made(string.Join('|', meshes.Select(m => m.Mesh)), placed, new IReadOnlyList<TurnJoint>?[placed.Length]);
    }

    /// <summary>
    /// A building's parts laid out at its origin, drawn moving; their joints kept apart (this draw turns them), null without the data.
    /// </summary>
    static Made? Building(Game.GameHost host, string key, string id)
    {
        if (host.Scene.Database is not { } db || db.Find(id) is not { } record) return null;

        var laid = WorldObjectLayout.Building(db, record, key, Vector3.Zero, Quaternion.Identity, new BuildingState()).ToArray();
        return new Made(id, [.. laid.Select(m => m with { Moving = true, Joints = null })], [.. laid.Select(m => m.Joints)]);
    }

    /// <summary>
    /// A part's transform turned about its joints by the turret's aim (as laid when it has none, or no pose).
    /// </summary>
    static Matrix4x4 Turned(Matrix4x4 laid, IReadOnlyList<TurnJoint>? joints, TurretPose? pose)
    {
        if (joints is null || pose is null) return laid;

        var m = laid;
        for (int k = joints.Count - 1; k >= 0; k--)
        {
            float angle = pose.AngleOf(joints[k].PartId);
            if (angle == 0) continue;

            var pivot = joints[k].Pivot;
            m *= Matrix4x4.CreateTranslation(-pivot) * Matrix4x4.CreateFromAxisAngle(joints[k].Axis, angle) * Matrix4x4.CreateTranslation(pivot);
        }

        return m;
    }
}

/// <summary>
/// The code mods' generated sounds on the graphical host (<see cref="ModStreams"/>): their sound objects from <see cref="FirstObject"/> up,
/// forgotten once their fade is over; all stopped at the main menu or another audio. Host thread, updated with the game's sounds.
/// </summary>
sealed class GameModStreamHost : IModStreamHost
{
    /// <summary>
    /// The first sound object of the mods' streams (doors 2^40, turrets 2^41, fed bodies 2^42, the mods' posted sounds 2^43).
    /// </summary>
    public const ulong FirstObject = 1UL << 44;

    /// <summary>
    /// The audio and the ears of the last update.
    /// </summary>
    (AudioSystem? Audio, Vector3 Ears) _at;
    /// <summary>
    /// The streams playing.
    /// </summary>
    readonly List<ModStream> _playing = [];
    /// <summary>
    /// The objects of stopped streams and the real time they are forgotten at.
    /// </summary>
    readonly List<(ulong Object, double At)> _ending = [];
    /// <summary>
    /// The next sound object.
    /// </summary>
    ulong _next = FirstObject;
    /// <summary>
    /// The real seconds the updates have run.
    /// </summary>
    double _clock;

    /// <summary>
    /// Once a frame with the game's sounds: the ears noted, and the objects of streams whose fade is over forgotten.
    /// </summary>
    internal void Update(AudioSystem audio, Vector3 ears, double realSeconds)
    {
        if (_at.Audio is not null && _at.Audio != audio) Reset();

        _at = (audio, ears);
        _clock += realSeconds;
        for (int k = _ending.Count - 1; k >= 0; k--)
        {
            if (_ending[k].At > _clock) continue;

            audio.Player.UnregisterObject(_ending[k].Object);
            _ending.RemoveAt(k);
        }
    }

    /// <inheritdoc/>
    public void Reset()
    {
        if (_at.Audio is { } audio)
        {
            foreach (var s in _playing) audio.Player.UnregisterObject(s.Object);
            foreach (var (o, _) in _ending) audio.Player.UnregisterObject(o);
        }

        foreach (var s in _playing) s.Alive = false;
        _playing.Clear();
        _ending.Clear();
        _at = (null, default);
    }

    /// <inheritdoc/>
    public ModStream? Play(ISampleStream stream, int rate, Vector3 at, float volumeDb, float reach)
    {
        if (_at.Audio is not { } audio) return null;

        var s = new ModStream { Object = _next++, Playing = audio.Player.NewPlaying(), Audio = audio };
        audio.Player.RegisterObject(s.Object);
        audio.Player.SetPosition(s.Object, at);
        audio.Player.PostStream(stream, rate, s.Object, volumeDb, s.Playing, reach);
        _playing.Add(s);
        return s;
    }

    /// <inheritdoc/>
    public void Move(ModStream s, Vector3 at)
    {
        if (s.Alive && ReferenceEquals(s.Audio, _at.Audio)) _at.Audio!.Player.SetPosition(s.Object, at);
    }

    /// <inheritdoc/>
    public void Stop(ModStream s, float seconds)
    {
        if (!s.Alive || !ReferenceEquals(s.Audio, _at.Audio) || _at.Audio is not { } audio) return;

        s.Alive = false;
        audio.Player.StopPlaying(s.Playing, seconds);
        _playing.Remove(s);
        _ending.Add((s.Object, _clock + seconds + 0.5));
    }

    /// <inheritdoc/>
    public float HeardDistanceSquared(Vector3 at) =>
        _at.Audio is { } audio ? audio.Player.HeardDistanceSquared(at, _at.Ears) : float.PositiveInfinity;
}

/// <summary>
/// The code mods' navmesh shapes on the graphical host (<see cref="ModNavigation"/>), dropped with the navmesh's buildings (<see cref="Forget"/>).
/// </summary>
sealed class GameModNavigationHost : IModNavigationHost
{
    /// <summary>
    /// The host whose navmesh takes the shapes (set when the mods' frames first run).
    /// </summary>
    internal Game.GameHost? Host { get; set; }

    /// <summary>
    /// The keys of the shapes in the navmesh.
    /// </summary>
    readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public int Generation { get; private set; }

    /// <inheritdoc/>
    public bool Set(NavRuntimeShape shape)
    {
        if (Host?.Nav is not { } nav) return false;

        nav.AddRuntimeShape(shape);
        _keys.Add(shape.Key);
        return true;
    }

    /// <inheritdoc/>
    public void Remove(string key)
    {
        if (_keys.Remove(key)) Host?.Nav?.RemoveRuntimeShape(key);
    }

    /// <inheritdoc/>
    public void Forget()
    {
        foreach (var key in _keys) Host?.Nav?.RemoveRuntimeShape(key);
        _keys.Clear();
        Generation++;
    }
}
