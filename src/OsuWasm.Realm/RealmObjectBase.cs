using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Realms.Schema;

namespace Realms;

public interface IRealmAccessor
{
    Realm? Realm { get; }
    bool IsManaged { get; }
    bool IsValid { get; }
    bool IsFrozen { get; }
    int BacklinksCount { get; }
    RealmValue GetValue(string propertyName);
    void SetValue(string propertyName, RealmValue val);
    void SetValueUnique(string propertyName, RealmValue val);
    IList<T> GetListValue<T>(string propertyName);
    IQueryable<T> GetBacklinks<T>(string propertyName) where T : IRealmObjectBase;
}

public interface ISettableManagedAccessor
{
    void SetManagedAccessor(IRealmAccessor accessor, Realms.Weaving.IRealmObjectHelper? helper = null, bool update = false, bool skipDefaults = false);
}

public interface IRealmObjectBase : ISettableManagedAccessor
{
    IRealmAccessor? Accessor { get; }
    bool IsManaged { get; }
    bool IsValid { get; }
    bool IsFrozen { get; }
    Realm? Realm { get; }
    int BacklinksCount { get; }
}

public interface IRealmObject : IRealmObjectBase
{
}

public interface IEmbeddedObject : IRealmObjectBase
{
}

public sealed class ManagedAccessor : IRealmAccessor
{
    private readonly object accessorLock = new();
    internal RealmDatabase? Database { get; set; }
    internal Realm? OwnerRealm { get; set; }
    internal RealmObjectBase? OwnerObject { get; set; }
    internal Type ObjectType { get; set; } = typeof(object);
    internal long InternalId { get; set; }
    internal RealmValue PrimaryKey { get; set; }
    internal Dictionary<string, RealmValue> Values { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, object> Lists { get; } = new(StringComparer.Ordinal);
    internal bool ValidFlag { get; set; } = true;
    internal bool FrozenFlag { get; set; }

    public Realm? Realm => OwnerRealm;
    public bool IsManaged => Database != null;
    public bool IsValid => ValidFlag && (Database == null || !Database.IsRemoved(OwnerObject));
    public bool IsFrozen => FrozenFlag;
    public int BacklinksCount => (Database != null && OwnerObject != null) ? Database.CountBacklinks(OwnerObject) : 0;

    internal KeyValuePair<string, RealmValue>[] SnapshotValues()
    {
        lock (accessorLock)
            return Values.ToArray();
    }

    internal KeyValuePair<string, object>[] SnapshotLists()
    {
        lock (accessorLock)
            return Lists.ToArray();
    }

    public RealmValue GetValue(string propertyName)
    {
        lock (accessorLock)
            return Values.TryGetValue(propertyName, out var val) ? val : RealmValue.Null;
    }

    public void SetValue(string propertyName, RealmValue val)
    {
        if (val.RawValue is RealmObjectBase linked && !linked.IsManaged && Database != null && OwnerRealm != null)
        {
            if (linked is EmbeddedObject emb)
                Database.AttachEmbedded(emb, OwnerRealm);
            else if (linked is RealmObject ro)
                Database.AddInternal(ro, update: true, OwnerRealm);
        }

        lock (accessorLock)
            Values[propertyName] = val;

        if (Database != null && OwnerObject != null)
        {
            Database.MarkModified(OwnerObject, ObjectType);
            OwnerObject.NotifyPropertyChanged(propertyName);
        }
    }

    public void SetValueUnique(string propertyName, RealmValue val)
    {
        PrimaryKey = val;
        if (Database != null && OwnerObject != null)
            Database.RegisterPrimaryKey(ObjectType, val, OwnerObject);
        SetValue(propertyName, val);
    }

    public IList<T> GetListValue<T>(string propertyName)
    {
        lock (accessorLock)
        {
            if (Lists.TryGetValue(propertyName, out var existing) && existing is RealmManagedList<T> typed)
                return typed;

            var list = new RealmManagedList<T>(this, propertyName);
            if (existing is IEnumerable oldEnum)
            {
                foreach (var item in oldEnum)
                {
                    if (item is T t)
                        list.AddInternalWithoutNotify(t);
                }
            }
            Lists[propertyName] = list;
            return list;
        }
    }

    public IQueryable<T> GetBacklinks<T>(string propertyName) where T : IRealmObjectBase
    {
        if (Database == null || OwnerObject == null || OwnerRealm == null)
            return Enumerable.Empty<T>().AsQueryable();

        return Database.GetBacklinksQuery<T>(OwnerObject, propertyName, OwnerRealm);
    }
}

public abstract class RealmObjectBase : IRealmObjectBase, ISettableManagedAccessor, INotifyPropertyChanged, IReflectableType
{
    private Dictionary<string, object>? unmanagedLists;
    internal ManagedAccessor? Managed { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    [Ignored]
    public IRealmAccessor? Accessor => Managed;

    [Ignored]
    public bool IsManaged => Managed != null && Managed.IsManaged;

    [Ignored]
    public bool IsValid => Managed?.IsValid ?? true;

    [Ignored]
    public bool IsFrozen => Managed?.IsFrozen ?? false;

    [Ignored]
    public Realm? Realm => Managed?.Realm;

    [Ignored]
    public int BacklinksCount => Managed?.BacklinksCount ?? 0;

    protected RealmValue GetValue(string propertyName)
    {
        if (Managed != null)
            return Managed.GetValue(propertyName);
        return RealmValue.Null;
    }

    protected void SetValue(string propertyName, RealmValue val)
    {
        if (Managed != null)
            Managed.SetValue(propertyName, val);
    }

    protected void SetValueUnique(string propertyName, RealmValue val)
    {
        if (Managed != null)
            Managed.SetValueUnique(propertyName, val);
    }

    protected IList<T> GetListValue<T>(string propertyName)
    {
        if (Managed != null)
            return Managed.GetListValue<T>(propertyName);

        unmanagedLists ??= new Dictionary<string, object>(StringComparer.Ordinal);
        if (unmanagedLists.TryGetValue(propertyName, out var existing) && existing is List<T> typed)
            return typed;

        var list = new List<T>();
        unmanagedLists[propertyName] = list;
        return list;
    }

    protected IQueryable<T> GetBacklinks<T>(string propertyName) where T : IRealmObjectBase
    {
        if (Managed != null)
            return Managed.GetBacklinks<T>(propertyName);

        return Enumerable.Empty<T>().AsQueryable();
    }

    protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
    {
        if (!string.IsNullOrEmpty(propertyName))
            NotifyPropertyChanged(propertyName);
    }

    internal void NotifyPropertyChanged(string propertyName)
    {
        OnPropertyChanged(propertyName);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected virtual void OnPropertyChanged(string propertyName)
    {
    }

    public void SetManagedAccessor(IRealmAccessor accessor, Realms.Weaving.IRealmObjectHelper? helper = null, bool update = false, bool skipDefaults = false)
    {
        var ma = accessor as ManagedAccessor;
        Managed = ma;
        if (ma != null)
            ma.OwnerObject = this;

        if (ma != null && helper != null)
            helper.CopyToRealm(this, update, skipDefaults);
    }

    public TypeInfo GetTypeInfo() => GetType().GetTypeInfo();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj))
            return true;
        if (obj is not RealmObjectBase other)
            return false;
        if (IsManaged && other.IsManaged)
            return Managed!.Database == other.Managed!.Database &&
                   Managed.ObjectType == other.Managed.ObjectType &&
                   Managed.InternalId == other.Managed.InternalId;
        return false;
    }

    public override int GetHashCode()
    {
        if (IsManaged)
            return HashCode.Combine(Managed!.ObjectType, Managed.InternalId);
        return RuntimeHelpers.GetHashCode(this);
    }
}

public abstract class RealmObject : RealmObjectBase, IRealmObject
{
}

public abstract class EmbeddedObject : RealmObjectBase, IEmbeddedObject
{
}

internal interface IRealmCollectionBase
{
}

internal sealed class RealmManagedList<T> : IList<T>, IList, IRealmCollection<T>, IRealmCollectionBase
{
    private readonly ManagedAccessor owner;
    private readonly string propertyName;
    private readonly object listLock = new();
    private readonly List<T> items = [];

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public RealmManagedList(ManagedAccessor owner, string propertyName)
    {
        this.owner = owner;
        this.propertyName = propertyName;
    }

    public bool IsValid => owner.IsValid;
    public bool IsFrozen => owner.IsFrozen;
    public Realm? Realm => owner.Realm;

    public T this[int index]
    {
        get
        {
            lock (listLock)
                return items[index];
        }
        set
        {
            var prepared = EnsureManagedItem(value);
            lock (listLock)
                items[index] = prepared;
            NotifyMutated();
        }
    }

    object? IList.this[int index]
    {
        get
        {
            lock (listLock)
                return items[index];
        }
        set => this[index] = (T)value!;
    }

    public int Count
    {
        get
        {
            lock (listLock)
                return items.Count;
        }
    }
    public bool IsReadOnly => false;
    bool IList.IsFixedSize => false;
    bool ICollection.IsSynchronized => true;
    object ICollection.SyncRoot => listLock;

    internal void AddInternalWithoutNotify(T item)
    {
        var prepared = EnsureManagedItem(item);
        lock (listLock)
            items.Add(prepared);
    }

    private T EnsureManagedItem(T item)
    {
        if (item is RealmObjectBase rob && !rob.IsManaged && owner.Database != null && owner.OwnerRealm != null)
        {
            if (rob is EmbeddedObject emb)
                owner.Database.AttachEmbedded(emb, owner.OwnerRealm);
            else if (rob is RealmObject ro)
                owner.Database.AddInternal(ro, update: true, owner.OwnerRealm);
        }
        return item;
    }

    private void NotifyMutated()
    {
        if (owner.Database != null && owner.OwnerObject != null)
        {
            owner.Database.MarkModified(owner.OwnerObject, owner.ObjectType);
            owner.OwnerObject.NotifyPropertyChanged(propertyName);
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void Add(T item)
    {
        var prepared = EnsureManagedItem(item);
        lock (listLock)
            items.Add(prepared);
        NotifyMutated();
    }

    int IList.Add(object? value)
    {
        var prepared = EnsureManagedItem((T)value!);
        int idx;
        lock (listLock)
        {
            items.Add(prepared);
            idx = items.Count - 1;
        }
        NotifyMutated();
        return idx;
    }

    public void Clear()
    {
        lock (listLock)
            items.Clear();
        NotifyMutated();
    }

    public bool Contains(T item)
    {
        lock (listLock)
            return items.Contains(item);
    }
    bool IList.Contains(object? value) => value is T t && Contains(t);

    public void CopyTo(T[] array, int arrayIndex)
    {
        lock (listLock)
            items.CopyTo(array, arrayIndex);
    }
    void ICollection.CopyTo(Array array, int index)
    {
        lock (listLock)
            ((ICollection)items).CopyTo(array, index);
    }

    public IEnumerator<T> GetEnumerator()
    {
        List<T> snapshot;
        lock (listLock)
            snapshot = items.ToList();
        return snapshot.GetEnumerator();
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int IndexOf(T item)
    {
        lock (listLock)
            return items.IndexOf(item);
    }
    public int IndexOf(object? item) => item is T t ? IndexOf(t) : -1;

    public void Insert(int index, T item)
    {
        var prepared = EnsureManagedItem(item);
        lock (listLock)
            items.Insert(index, prepared);
        NotifyMutated();
    }

    void IList.Insert(int index, object? value) => Insert(index, (T)value!);

    public bool Remove(T item)
    {
        bool removed;
        lock (listLock)
            removed = items.Remove(item);
        if (removed)
        {
            NotifyMutated();
            return true;
        }
        return false;
    }

    void IList.Remove(object? value)
    {
        if (value is T t)
            Remove(t);
    }

    public void RemoveAt(int index)
    {
        lock (listLock)
            items.RemoveAt(index);
        NotifyMutated();
    }

    public IDisposable SubscribeForNotifications(NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathsCollection = null)
    {
        if (owner.Database == null)
            return new ActionDisposable(() => { });

        return owner.Database.RegisterQuerySubscription(this, () =>
        {
            lock (listLock)
                return items.ToList();
        }, typeof(T), callback);
    }

    public IRealmCollection<T> Freeze()
    {
        if (owner.Database != null && owner.OwnerRealm != null)
        {
            List<T> snapshot;
            lock (listLock)
                snapshot = items.ToList();
            return new RealmQuery<T>(owner.Database, owner.OwnerRealm.Freeze(), () => snapshot);
        }

        return this;
    }
}
