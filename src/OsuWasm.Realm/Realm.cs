using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Realms.Schema;
using Realms.Weaving;

namespace Realms;

public static class RealmPersistenceHooks
{
    public static Action<string>? OnDatabaseWritten { get; set; }
    public static Action<string>? OnDatabaseDeleted { get; set; }
}

public abstract class RealmConfigurationBase
{
    public static string DefaultRealmName => "default.realm";

    public string DatabasePath { get; protected set; }
    public string? FallbackPipePath { get; set; }
    public bool IsDynamic { get; set; }
    public RealmSchema Schema { get; set; } = new();
    public ulong SchemaVersion { get; set; }
    public ulong MaxNumberOfActiveVersions { get; set; }

    protected RealmConfigurationBase(string? optionalPath = null)
    {
        DatabasePath = GetPathToRealm(optionalPath);
    }

    public static string GetPathToRealm(string? optionalPath = null)
    {
        if (string.IsNullOrWhiteSpace(optionalPath))
            return Path.GetFullPath(DefaultRealmName);

        return Path.GetFullPath(optionalPath.Replace('\\', Path.DirectorySeparatorChar));
    }
}

public sealed class RealmConfiguration : RealmConfigurationBase
{
    public delegate void MigrationCallbackDelegate(Migration migration, ulong lastSchemaVersion);

    public bool ShouldDeleteIfMigrationNeeded { get; set; }
    public bool IsReadOnly { get; set; }
    public MigrationCallbackDelegate? MigrationCallback { get; set; }
    public byte[]? EncryptionKey { get; set; }

    public static RealmConfigurationBase DefaultConfiguration { get; set; } = new RealmConfiguration();

    public RealmConfiguration(string? optionalPath = null)
        : base(optionalPath)
    {
    }

    public RealmConfiguration ConfigWithPath(string newConfigPath) => new(newConfigPath)
    {
        SchemaVersion = SchemaVersion,
        IsReadOnly = IsReadOnly,
        IsDynamic = IsDynamic,
        MigrationCallback = MigrationCallback,
        ShouldDeleteIfMigrationNeeded = ShouldDeleteIfMigrationNeeded,
        FallbackPipePath = FallbackPipePath
    };
}

public sealed class Migration
{
    public Realm OldRealm { get; }
    public Realm NewRealm { get; }

    internal Migration(Realm oldRealm, Realm newRealm)
    {
        OldRealm = oldRealm;
        NewRealm = newRealm;
    }

    public bool RemoveType(string typeName) => true;
    public void RenameProperty(string typeName, string oldPropertyName, string newPropertyName) { }
    public T? FindInNewRealm<T>(IRealmObject obj) where T : class => obj as T;
}

public enum TransactionState
{
    Running = 0,
    Committed = 1,
    RolledBack = 2
}

public sealed class Transaction : IDisposable
{
    private readonly Realm realm;
    public TransactionState State { get; private set; } = TransactionState.Running;

    internal Transaction(Realm realm) => this.realm = realm;

    public void Commit()
    {
        if (State != TransactionState.Running)
            return;

        State = TransactionState.Committed;
        realm.CompleteWriteTransaction(commit: true);
    }

    public Task CommitAsync(CancellationToken cancellationToken = default)
    {
        Commit();
        return Task.CompletedTask;
    }

    public void Rollback()
    {
        if (State != TransactionState.Running)
            return;

        State = TransactionState.RolledBack;
        realm.CompleteWriteTransaction(commit: false);
    }

    public void Dispose()
    {
        if (State == TransactionState.Running)
            Rollback();
    }
}

internal interface ISubscriptionEntry
{
    Type ElementType { get; }
    SynchronizationContext? OwnerSyncContext { get; }
    void DeliverInitial();
    void CheckAndDeliver();
    void CheckAndDeliverOnOwnerContext()
    {
        var ctx = OwnerSyncContext;
        if (ctx != null && !ReferenceEquals(ctx, SynchronizationContext.Current))
            ctx.Post(_ => CheckAndDeliver(), null);
        else
            CheckAndDeliver();
    }
}

internal sealed class QuerySubscriptionEntry<T> : ISubscriptionEntry
{
    private readonly IRealmCollection<T> collection;
    private readonly Func<IEnumerable<T>> snapshotFactory;
    private readonly NotificationCallbackDelegate<T> callback;
    private readonly SynchronizationContext? syncCtx;
    private List<T> previousSnapshot = [];
    private bool initialDelivered;
    private volatile bool disposed;

    public Type ElementType { get; }
    public SynchronizationContext? OwnerSyncContext => syncCtx;

    public QuerySubscriptionEntry(
        IRealmCollection<T> collection,
        Func<IEnumerable<T>> snapshotFactory,
        Type elementType,
        NotificationCallbackDelegate<T> callback)
    {
        this.collection = collection;
        this.snapshotFactory = snapshotFactory;
        ElementType = elementType;
        this.callback = callback;
        syncCtx = SynchronizationContext.Current;
    }

    public void Dispose() => disposed = true;

    public void DeliverInitial()
    {
        if (disposed || initialDelivered)
            return;

        previousSnapshot = snapshotFactory().ToList();
        initialDelivered = true;

        void invoke()
        {
            if (!disposed)
                callback(collection, null);
        }

        if (syncCtx != null && !ReferenceEquals(syncCtx, SynchronizationContext.Current))
            syncCtx.Post(_ => invoke(), null);
        else
            invoke();
    }

    public void CheckAndDeliver()
    {
        if (disposed)
            return;

        if (!initialDelivered)
        {
            DeliverInitial();
            return;
        }

        var current = snapshotFactory().ToList();
        var deleted = new List<int>();
        var inserted = new List<int>();
        var modified = new List<int>();

        for (int i = 0; i < previousSnapshot.Count; i++)
        {
            if (!current.Contains(previousSnapshot[i]))
                deleted.Add(i);
        }

        for (int i = 0; i < current.Count; i++)
        {
            var item = current[i];
            if (!previousSnapshot.Contains(item))
                inserted.Add(i);
            else if (item is RealmObjectBase rob && rob.Managed != null &&
                     rob.Managed.Database != null &&
                     rob.Managed.Database.WasModifiedInLastCommit(rob))
                modified.Add(i);
        }

        if (deleted.Count == 0 && inserted.Count == 0 && modified.Count == 0)
            return;

        previousSnapshot = current;
        var changeSet = new ChangeSet(
            insertedIndices: [.. inserted],
            modifiedIndices: [.. modified],
            newModifiedIndices: [.. modified],
            deletedIndices: [.. deleted]);

        void invoke()
        {
            if (!disposed)
                callback(collection, changeSet);
        }

        if (syncCtx != null && !ReferenceEquals(syncCtx, SynchronizationContext.Current))
            syncCtx.Post(_ => invoke(), null);
        else
            invoke();
    }
}

internal sealed class RealmDatabase
{
    private static readonly ConcurrentDictionary<string, RealmDatabase> instances = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object schemaCacheLock = new();
    private static int cachedAssemblyCount = -1;
    private static List<(Type Type, string MapName)> cachedSchemaTypes = [];
    private static readonly Dictionary<string, Type> cachedByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Type> cachedByFullName = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, IRealmObjectHelper?> helperCache = new();

    public string DatabasePath { get; }
    public ulong SchemaVersion { get; private set; }
    public object SyncLock { get; } = new();

    private readonly Dictionary<Type, List<RealmObjectBase>> tables = new();
    private readonly Dictionary<(Type Type, RealmValue Key), RealmObjectBase> primaryKeys = new();
    private readonly Dictionary<Type, string?> primaryKeyPropNames = new();
    private readonly HashSet<RealmObjectBase> removedObjects = [];
    private readonly HashSet<RealmObjectBase> modifiedInTx = [];
    private readonly HashSet<RealmObjectBase> lastCommittedModified = [];
    private readonly List<ISubscriptionEntry> subscriptions = [];
    private long nextInternalId = 1;
    private bool loadedFromDisk;
    internal long ChangeVersion { get; private set; }

    private RealmDatabase(string databasePath)
    {
        DatabasePath = databasePath;
    }

    public static RealmDatabase GetOrCreate(RealmConfigurationBase config)
    {
        string norm = config.DatabasePath.Replace('\\', '/');
        return instances.GetOrAdd(norm, p => new RealmDatabase(p));
    }

    public static void Delete(RealmConfigurationBase config)
    {
        string norm = config.DatabasePath.Replace('\\', '/');
        instances.TryRemove(norm, out _);
        if (File.Exists(config.DatabasePath))
            File.Delete(config.DatabasePath);
        RealmPersistenceHooks.OnDatabaseDeleted?.Invoke(config.DatabasePath);
    }

    internal void EnsureLoaded(RealmConfigurationBase config, Realm ownerRealm)
    {
        lock (SyncLock)
        {
            if (loadedFromDisk)
                return;

            loadedFromDisk = true;
            SchemaVersion = config.SchemaVersion;

            if (File.Exists(DatabasePath))
            {
                try
                {
                    RealmPersistenceSerializer.LoadInto(this, ownerRealm, DatabasePath);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[OsuWasm.Realm] Failed to load '{DatabasePath}': {ex}");
                }
            }
        }
    }

    private static List<(Type Type, string MapName)> EnsureSchemaCachePopulated()
    {
        lock (schemaCacheLock)
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (assemblies.Length == cachedAssemblyCount && cachedSchemaTypes.Count > 0)
                return cachedSchemaTypes;

            var list = new List<(Type Type, string MapName)>();
            var seen = new HashSet<Type>();

            void addCandidate(Type t)
            {
                if (t.IsAbstract || !seen.Add(t))
                    return;

                if (!typeof(RealmObject).IsAssignableFrom(t) && !typeof(EmbeddedObject).IsAssignableFrom(t))
                    return;

                string mapName = Attribute.GetCustomAttribute(t, typeof(MapToAttribute)) is MapToAttribute map && !string.IsNullOrEmpty(map.Mapping)
                    ? map.Mapping
                    : t.Name;
                list.Add((t, mapName));
                cachedByName[mapName] = t;
                cachedByName[t.Name] = t;
                cachedByFullName[t.FullName ?? t.Name] = t;
            }

            foreach (var defaultType in RealmSchema.DefaultTypes)
                addCandidate(defaultType);

            foreach (var asm in assemblies)
            {
                bool isWoven;
                try
                {
                    isWoven = asm.IsDefined(typeof(WovenAssemblyAttribute), inherit: false);
                }
                catch
                {
                    continue;
                }

                if (!isWoven)
                    continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch { continue; }

                foreach (var t in types)
                    addCandidate(t);
            }

            cachedSchemaTypes = list;
            cachedAssemblyCount = assemblies.Length;
            return cachedSchemaTypes;
        }
    }

    public void RegisterSchemaTypes(RealmSchema schema)
    {
        foreach (var (t, _) in EnsureSchemaCachePopulated())
            schema.Register(t);
    }

    public Type? ResolveTypeByClassName(string className)
    {
        EnsureSchemaCachePopulated();
        lock (schemaCacheLock)
            return cachedByName.TryGetValue(className, out var t) ? t : null;
    }

    internal Type? ResolveTypeByFullName(string fullName)
    {
        EnsureSchemaCachePopulated();
        lock (schemaCacheLock)
            return cachedByFullName.TryGetValue(fullName, out var t) ? t : null;
    }

    public List<RealmObjectBase> GetTable(Type type)
    {
        lock (SyncLock)
        {
            if (!tables.TryGetValue(type, out var list))
            {
                list = [];
                tables[type] = list;
            }
            return list;
        }
    }

    internal RealmObjectBase[] GetTableSnapshot(Type type)
    {
        lock (SyncLock)
        {
            return tables.TryGetValue(type, out var list) ? list.ToArray() : Array.Empty<RealmObjectBase>();
        }
    }

    public bool IsRemoved(RealmObjectBase? obj)
    {
        if (obj == null)
            return false;
        lock (SyncLock)
            return removedObjects.Contains(obj);
    }

    public bool WasModifiedInLastCommit(RealmObjectBase obj)
    {
        lock (SyncLock)
            return lastCommittedModified.Contains(obj);
    }

    public void MarkModified(RealmObjectBase obj, Type type)
    {
        lock (SyncLock)
        {
            ChangeVersion++;
            modifiedInTx.Add(obj);
        }
    }

    public void RegisterPrimaryKey(Type type, RealmValue pk, RealmObjectBase obj)
    {
        if (pk.IsNull)
            return;
        lock (SyncLock)
            primaryKeys[(type, pk)] = obj;
    }

    internal static IRealmObjectHelper? GetHelper(Type type)
    {
        return helperCache.GetOrAdd(type, static t =>
        {
            if (Attribute.GetCustomAttribute(t, typeof(WovenAttribute)) is WovenAttribute wa)
                return Activator.CreateInstance(wa.HelperType) as IRealmObjectHelper;
            return null;
        });
    }

    internal string? GetPrimaryKeyPropertyName(Type type)
    {
        lock (SyncLock)
        {
            if (primaryKeyPropNames.TryGetValue(type, out var cached))
                return cached;
        }

        string? pk = null;
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (Attribute.IsDefined(p, typeof(PrimaryKeyAttribute)))
            {
                pk = Attribute.GetCustomAttribute(p, typeof(MapToAttribute)) is MapToAttribute map && !string.IsNullOrEmpty(map.Mapping)
                    ? map.Mapping
                    : p.Name;
                break;
            }
        }

        lock (SyncLock)
            primaryKeyPropNames[type] = pk;
        return pk;
    }

    public T AddInternal<T>(T obj, bool update, Realm ownerRealm, bool skipPersistenceAttach = false) where T : RealmObjectBase
    {
        var type = obj.GetType();
        var helper = GetHelper(type);
        RealmValue pk = RealmValue.Null;
        bool hasPk = helper != null && helper.TryGetPrimaryKeyValue(obj, out pk) && !pk.IsNull;
        string? pkProp = hasPk ? GetPrimaryKeyPropertyName(type) : null;

        lock (SyncLock)
        {
            if (obj.IsManaged && obj.Managed!.Database == this)
                return obj;

            if (hasPk && primaryKeys.TryGetValue((type, pk), out var existing))
            {
                if (!update)
                    throw new Exceptions.RealmException($"Duplicate primary key {pk} for {type.Name}.");

                if (helper != null && existing.Managed != null)
                {
                    var temp = new ManagedAccessor
                    {
                        Database = this,
                        OwnerRealm = ownerRealm,
                        ObjectType = type,
                        InternalId = existing.Managed.InternalId,
                        PrimaryKey = pk
                    };
                    if (!string.IsNullOrEmpty(pkProp))
                        temp.Values[pkProp] = pk;
                    obj.SetManagedAccessor(temp, helper, update: true, skipDefaults: false);
                    foreach (var (k, v) in temp.Values)
                        existing.Managed.SetValue(k, v);
                    if (!string.IsNullOrEmpty(pkProp))
                        existing.Managed.SetValue(pkProp, pk);
                }
                return (T)existing;
            }

            var accessor = new ManagedAccessor
            {
                Database = this,
                OwnerRealm = ownerRealm,
                ObjectType = type,
                InternalId = nextInternalId++,
                PrimaryKey = pk
            };
            if (hasPk && !string.IsNullOrEmpty(pkProp))
                accessor.Values[pkProp] = pk;

            var table = GetTable(type);
            table.Add(obj);
            if (hasPk)
                primaryKeys[(type, pk)] = obj;
            removedObjects.Remove(obj);

            obj.SetManagedAccessor(accessor, helper, update, skipDefaults: false);
            MarkModified(obj, type);
            return obj;
        }
    }

    public void AttachEmbedded(EmbeddedObject embedded, Realm ownerRealm)
    {
        lock (SyncLock)
        {
            if (embedded.IsManaged && embedded.Managed!.Database == this)
                return;

            var type = embedded.GetType();
            var helper = GetHelper(type);
            var accessor = new ManagedAccessor
            {
                Database = this,
                OwnerRealm = ownerRealm,
                ObjectType = type,
                InternalId = nextInternalId++
            };
            embedded.SetManagedAccessor(accessor, helper, update: false, skipDefaults: false);
        }
    }

    public RealmObjectBase? Find(Type type, RealmValue key)
    {
        if (key.IsNull)
            return null;

        lock (SyncLock)
        {
            if (primaryKeys.TryGetValue((type, key), out var found) && !removedObjects.Contains(found))
                return found;

            string? pkProp = GetPrimaryKeyPropertyName(type);
            if (pkProp != null)
            {
                foreach (var obj in GetTable(type))
                {
                    if (obj.Managed != null && Equals(obj.Managed.GetValue(pkProp), key))
                    {
                        primaryKeys[(type, key)] = obj;
                        return obj;
                    }
                }
            }
            return null;
        }
    }

    public void Remove(IRealmObjectBase obj)
    {
        if (obj is not RealmObjectBase rob)
            return;

        lock (SyncLock)
        {
            var type = rob.GetType();
            GetTable(type).Remove(rob);
            if (rob.Managed != null && !rob.Managed.PrimaryKey.IsNull)
                primaryKeys.Remove((type, rob.Managed.PrimaryKey));
            removedObjects.Add(rob);
            if (rob.Managed != null)
                rob.Managed.ValidFlag = false;
            MarkModified(rob, type);
        }
    }

    public ISubscriptionEntry[] CommitTransactionAndPersist(Realm ownerRealm)
    {
        lock (SyncLock)
        {
            lastCommittedModified.Clear();
            foreach (var m in modifiedInTx)
                lastCommittedModified.Add(m);
            modifiedInTx.Clear();

            try
            {
                string? dir = Path.GetDirectoryName(DatabasePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                RealmPersistenceSerializer.SaveFrom(this, DatabasePath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[OsuWasm.Realm] Failed to save '{DatabasePath}': {ex}");
            }
        }

        lock (subscriptions)
            return subscriptions.ToArray();
    }

    public void CommitTransaction(Realm ownerRealm)
    {
        var subs = CommitTransactionAndPersist(ownerRealm);
        RealmPersistenceHooks.OnDatabaseWritten?.Invoke(DatabasePath);
        foreach (var sub in subs)
            sub.CheckAndDeliverOnOwnerContext();
    }

    public void RollbackTransaction()
    {
        lock (SyncLock)
            modifiedInTx.Clear();
    }

    public IDisposable RegisterQuerySubscription<T>(
        IRealmCollection<T> collection,
        Func<IEnumerable<T>> snapshotFactory,
        Type elementType,
        NotificationCallbackDelegate<T> callback)
    {
        var entry = new QuerySubscriptionEntry<T>(collection, snapshotFactory, elementType, callback);
        lock (subscriptions)
            subscriptions.Add(entry);

        entry.DeliverInitial();

        return new ActionDisposable(() =>
        {
            entry.Dispose();
            lock (subscriptions)
                subscriptions.Remove(entry);
        });
    }

    private RealmObjectBase[] GetCandidatesSnapshot(Type type)
    {
        if (!typeof(EmbeddedObject).IsAssignableFrom(type))
            return GetTableSnapshot(type);

        var collected = new List<RealmObjectBase>();
        var visited = new HashSet<RealmObjectBase>(ReferenceEqualityComparer.Instance);

        void visit(RealmObjectBase obj)
        {
            if (obj.Managed == null || !visited.Add(obj))
                return;

            if (type.IsAssignableFrom(obj.GetType()))
                collected.Add(obj);

            foreach (var (_, val) in obj.Managed.SnapshotValues())
            {
                if (val.Type == RealmValueType.Object && val.RawValue is EmbeddedObject child)
                    visit(child);
            }

            foreach (var (_, listObj) in obj.Managed.SnapshotLists())
            {
                if (listObj is ICollection col)
                {
                    object[] elems;
                    lock (col.SyncRoot)
                    {
                        elems = new object[col.Count];
                        col.CopyTo(elems, 0);
                    }
                    foreach (var elem in elems)
                    {
                        if (elem is EmbeddedObject child)
                            visit(child);
                    }
                }
                else if (listObj is IEnumerable en)
                {
                    foreach (var elem in en)
                    {
                        if (elem is EmbeddedObject child)
                            visit(child);
                    }
                }
            }
        }

        foreach (var table in SnapshotAllTables())
        {
            foreach (var item in table)
                visit(item);
        }

        return collected.ToArray();
    }

    public IQueryable<T> GetBacklinksQuery<T>(RealmObjectBase target, string backlinkPropertyName, Realm ownerRealm) where T : IRealmObjectBase
    {
        var prop = target.GetType().GetProperty(backlinkPropertyName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        string? sourceProp = (prop?.GetCustomAttribute<BacklinkAttribute>())?.Property;

        return new RealmQuery<T>(this, ownerRealm, () =>
        {
            var results = new List<T>();
            if (string.IsNullOrEmpty(sourceProp))
                return results;

            var candidates = GetCandidatesSnapshot(typeof(T));
            foreach (var item in candidates)
            {
                if (item is not T typed)
                    continue;

                if (MatchesLink(item, sourceProp, target))
                    results.Add(typed);
            }
            return results;
        });
    }

    public int CountBacklinks(RealmObjectBase target)
    {
        int count = 0;
        var props = target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var p in props)
        {
            var bl = p.GetCustomAttribute<BacklinkAttribute>();
            if (bl == null)
                continue;

            Type? elementType = null;
            if (p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(IQueryable<>))
                elementType = p.PropertyType.GetGenericArguments()[0];

            if (elementType == null)
                continue;

            foreach (var item in GetCandidatesSnapshot(elementType))
            {
                if (MatchesLink(item, bl.Property, target))
                    count++;
            }
        }
        return count;
    }

    private static bool MatchesLink(RealmObjectBase source, string sourceProp, RealmObjectBase target)
    {
        var sp = source.GetType().GetProperty(sourceProp, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (sp == null)
            return false;

        object? val = sp.GetValue(source);
        if (ReferenceEquals(val, target) || Equals(val, target))
            return true;

        if (val is IEnumerable en && val is not string)
        {
            foreach (var elem in en)
            {
                if (ReferenceEquals(elem, target) || Equals(elem, target))
                    return true;

                if (elem is RealmObjectBase emb)
                {
                    foreach (var ep in emb.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (typeof(RealmObjectBase).IsAssignableFrom(ep.PropertyType))
                        {
                            object? inner = ep.GetValue(emb);
                            if (ReferenceEquals(inner, target) || Equals(inner, target))
                                return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    internal IReadOnlyDictionary<Type, List<RealmObjectBase>> AllTables => tables;

    internal long AllocateInternalId()
    {
        lock (SyncLock)
            return nextInternalId++;
    }

    internal void AdvanceInternalIdPast(long id)
    {
        lock (SyncLock)
        {
            if (id >= nextInternalId)
                nextInternalId = id + 1;
        }
    }

    internal RealmObjectBase[][] SnapshotAllTables()
    {
        lock (SyncLock)
            return tables.Values.Select(t => t.ToArray()).ToArray();
    }
}

public sealed class Realm : IDisposable
{
    public readonly struct Dynamic
    {
        private readonly Realm realm;

        internal Dynamic(Realm realm) => this.realm = realm;

        public IQueryable<IRealmObject> All(string className)
        {
            var type = realm.Database.ResolveTypeByClassName(className);
            if (type == null)
                return Enumerable.Empty<IRealmObject>().AsQueryable();

            return realm.Database.GetTableSnapshot(type).OfType<IRealmObject>().ToList().AsQueryable();
        }
    }

    internal RealmDatabase Database { get; }
    public RealmConfigurationBase Config { get; }
    public RealmSchema Schema { get; } = new();
    public Dynamic DynamicApi => new(this);
    public bool IsInTransaction { get; private set; }
    public bool IsFrozen { get; }
    public bool IsClosed { get; private set; }

    private Realm(RealmDatabase database, RealmConfigurationBase config)
    {
        Database = database;
        Config = config;
        database.RegisterSchemaTypes(Schema);
        lock (database.SyncLock)
            database.EnsureLoaded(config, this);
    }

    private Realm(RealmDatabase database, RealmConfigurationBase config, bool isFrozen)
    {
        Database = database;
        Config = config;
        IsFrozen = isFrozen;
        database.RegisterSchemaTypes(Schema);
    }

    public static Realm GetInstance(string databasePath)
        => GetInstance(new RealmConfiguration(databasePath));

    public static Realm GetInstance(RealmConfigurationBase config)
    {
        var db = RealmDatabase.GetOrCreate(config);
        return new Realm(db, config);
    }

    public static Task<Realm> GetInstanceAsync(RealmConfigurationBase config, CancellationToken cancellationToken = default)
        => Task.FromResult(GetInstance(config));

    public static bool Compact(RealmConfigurationBase config) => true;

    public static void DeleteRealm(RealmConfigurationBase configuration)
        => RealmDatabase.Delete(configuration);

    public IQueryable<T> All<T>() where T : IRealmObjectBase
        => new RealmQuery<T>(Database, this, () => Database.GetTableSnapshot(typeof(T)).Cast<T>());

    public T? Find<T>(long? primaryKey) where T : IRealmObjectBase
        => primaryKey.HasValue ? (T?)(object?)Database.Find(typeof(T), new RealmValue(primaryKey.Value, RealmValueType.Int)) : default;

    public T? Find<T>(int? primaryKey) where T : IRealmObjectBase
        => primaryKey.HasValue ? (T?)(object?)Database.Find(typeof(T), new RealmValue((long)primaryKey.Value, RealmValueType.Int)) : default;

    public T? Find<T>(string? primaryKey) where T : IRealmObjectBase
        => primaryKey != null ? (T?)(object?)Database.Find(typeof(T), new RealmValue(primaryKey, RealmValueType.String)) : default;

    public T? Find<T>(Guid? primaryKey) where T : IRealmObjectBase
        => primaryKey.HasValue ? (T?)(object?)Database.Find(typeof(T), new RealmValue(primaryKey.Value, RealmValueType.Guid)) : default;

    public T Add<T>(T obj, bool update = false) where T : IRealmObjectBase
    {
        if (obj is not RealmObjectBase rob)
            throw new ArgumentException("Object must derive from RealmObjectBase.", nameof(obj));

        lock (Database.SyncLock)
            return (T)(object)Database.AddInternal(rob, update, this);
    }

    public void Add<T>(IEnumerable<T> objs, bool update = false) where T : IRealmObjectBase
    {
        foreach (var item in objs)
            Add(item, update);
    }

    public Transaction BeginWrite()
    {
        IsInTransaction = true;
        return new Transaction(this);
    }

    public void Write(Action action)
    {
        using var tx = BeginWrite();
        action();
        tx.Commit();
    }

    public T Write<T>(Func<T> function)
    {
        using var tx = BeginWrite();
        var res = function();
        tx.Commit();
        return res;
    }

    public Task WriteAsync(Action action, CancellationToken cancellationToken = default)
    {
        Write(action);
        return Task.CompletedTask;
    }

    public Task<T> WriteAsync<T>(Func<T> function, CancellationToken cancellationToken = default)
        => Task.FromResult(Write(function));

    internal void CompleteWriteTransaction(bool commit)
    {
        IsInTransaction = false;
        if (!commit)
        {
            Database.RollbackTransaction();
            return;
        }

        ISubscriptionEntry[] subs = Database.CommitTransactionAndPersist(this);
        RealmPersistenceHooks.OnDatabaseWritten?.Invoke(Database.DatabasePath);
        foreach (var sub in subs)
            sub.CheckAndDeliverOnOwnerContext();
    }

    public void Remove(IRealmObjectBase obj)
    {
        lock (Database.SyncLock)
            Database.Remove(obj);
    }

    public void RemoveRange<T>(IQueryable<T> range) where T : IRealmObjectBase
    {
        foreach (var item in range.ToList())
            Remove(item);
    }

    public void RemoveAll<T>() where T : IRealmObjectBase
    {
        foreach (var item in Database.GetTableSnapshot(typeof(T)))
            Remove(item);
    }

    public void RemoveAll()
    {
        foreach (var table in Database.SnapshotAllTables())
        {
            foreach (var item in table)
                Remove(item);
        }
    }

    public bool Refresh() => true;

    public Task<bool> RefreshAsync() => Task.FromResult(true);

    public Realm Freeze() => new Realm(Database, Config, isFrozen: true);

    public void Dispose() => IsClosed = true;
}
