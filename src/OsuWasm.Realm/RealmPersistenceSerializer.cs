using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Realms;

internal sealed class SerializedSnapshot
{
    public string Format { get; set; } = "osuwasm-realm-v1";
    public ulong SchemaVersion { get; set; }
    public List<SerializedRow> Rows { get; set; } = [];
}

internal sealed class SerializedRow
{
    public string TypeName { get; set; } = string.Empty;
    public long Id { get; set; }
    public bool IsEmbedded { get; set; }
    public Dictionary<string, SerializedField> Fields { get; set; } = new();
    public Dictionary<string, List<SerializedField>> Lists { get; set; } = new();
}

internal sealed class SerializedField
{
    public string Kind { get; set; } = "Null"; // Null, Int, Bool, String, Data, Date, Float, Double, Guid, ObjRef, Embedded
    public string? Value { get; set; }
    public long RefId { get; set; }
    public SerializedRow? Embedded { get; set; }
}

[JsonSerializable(typeof(SerializedSnapshot))]
internal sealed partial class RealmSnapshotJsonContext : JsonSerializerContext;

/// <summary>
/// Persists managed RealmDatabase tables, embedded objects, lists, and object references as JSON.
/// </summary>
internal static class RealmPersistenceSerializer
{

    public static void SaveFrom(RealmDatabase db, string path)
    {
        var snap = new SerializedSnapshot
        {
            SchemaVersion = db.SchemaVersion
        };

        var seenIds = new HashSet<long>();
        foreach (var (_, table) in db.AllTables)
        {
            foreach (var obj in table)
            {
                if (obj.Managed == null || !seenIds.Add(obj.Managed.InternalId))
                    continue;

                snap.Rows.Add(SerializeObject(obj, isEmbedded: false));
            }
        }

        string tempPath = path + ".tmp";
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(snap, RealmSnapshotJsonContext.Default.SerializedSnapshot);
        File.WriteAllBytes(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
    }

    private static SerializedRow SerializeObject(RealmObjectBase obj, bool isEmbedded)
    {
        var ma = obj.Managed!;
        var row = new SerializedRow
        {
            TypeName = obj.GetType().FullName ?? obj.GetType().Name,
            Id = ma.InternalId,
            IsEmbedded = isEmbedded
        };

        foreach (var (k, v) in ma.SnapshotValues())
            row.Fields[k] = SerializeValue(v);

        foreach (var (listName, listObj) in ma.SnapshotLists())
        {
            object?[] snapshot;
            if (listObj is ICollection col)
            {
                lock (col.SyncRoot)
                {
                    snapshot = new object?[col.Count];
                    col.CopyTo(snapshot, 0);
                }
            }
            else if (listObj is IEnumerable en)
            {
                snapshot = en.Cast<object?>().ToArray();
            }
            else
            {
                continue;
            }

            var list = new List<SerializedField>();
            foreach (var elem in snapshot)
            {
                if (elem is RealmObjectBase rob)
                {
                    if (rob is EmbeddedObject && rob.Managed != null)
                        list.Add(new SerializedField { Kind = "Embedded", Embedded = SerializeObject(rob, isEmbedded: true) });
                    else if (rob.Managed != null)
                        list.Add(new SerializedField { Kind = "ObjRef", RefId = rob.Managed.InternalId });
                }
                else if (elem is bool b)
                {
                    list.Add(new SerializedField { Kind = "Bool", Value = b ? "true" : "false" });
                }
                else if (elem is sbyte or byte or short or ushort or int or uint or long)
                {
                    list.Add(new SerializedField { Kind = "Int", Value = Convert.ToInt64(elem, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) });
                }
                else if (elem is float f)
                {
                    list.Add(new SerializedField { Kind = "Float", Value = f.ToString("R", CultureInfo.InvariantCulture) });
                }
                else if (elem is double d)
                {
                    list.Add(new SerializedField { Kind = "Double", Value = d.ToString("R", CultureInfo.InvariantCulture) });
                }
                else if (elem is DateTimeOffset dto)
                {
                    list.Add(new SerializedField { Kind = "Date", Value = dto.ToString("O", CultureInfo.InvariantCulture) });
                }
                else if (elem is Guid g)
                {
                    list.Add(new SerializedField { Kind = "Guid", Value = g.ToString("D") });
                }
                else if (elem is byte[] rawBytes)
                {
                    list.Add(new SerializedField { Kind = "Data", Value = Convert.ToBase64String(rawBytes) });
                }
                else if (elem is string s)
                {
                    list.Add(new SerializedField { Kind = "String", Value = s });
                }
                else if (elem != null)
                {
                    list.Add(new SerializedField { Kind = "String", Value = elem.ToString() });
                }
            }
            row.Lists[listName] = list;
        }

        return row;
    }

    private static SerializedField SerializeValue(RealmValue v)
    {
        if (v.IsNull || v.RawValue == null)
            return new SerializedField { Kind = "Null" };

        return v.Type switch
        {
            RealmValueType.Bool => new SerializedField { Kind = "Bool", Value = ((bool)v) ? "true" : "false" },
            RealmValueType.Int => new SerializedField { Kind = "Int", Value = ((long)v).ToString(CultureInfo.InvariantCulture) },
            RealmValueType.Float => new SerializedField { Kind = "Float", Value = ((float)v).ToString("R", CultureInfo.InvariantCulture) },
            RealmValueType.Double => new SerializedField { Kind = "Double", Value = ((double)v).ToString("R", CultureInfo.InvariantCulture) },
            RealmValueType.String => new SerializedField { Kind = "String", Value = (string?)v },
            RealmValueType.Data => new SerializedField { Kind = "Data", Value = Convert.ToBase64String((byte[])v.RawValue) },
            RealmValueType.Date => new SerializedField { Kind = "Date", Value = ((DateTimeOffset)v).ToString("O", CultureInfo.InvariantCulture) },
            RealmValueType.Guid => new SerializedField { Kind = "Guid", Value = ((Guid)v).ToString("D") },
            RealmValueType.Object when v.RawValue is EmbeddedObject emb && emb.Managed != null =>
                new SerializedField { Kind = "Embedded", Embedded = SerializeObject(emb, isEmbedded: true) },
            RealmValueType.Object when v.RawValue is RealmObjectBase rob && rob.Managed != null =>
                new SerializedField { Kind = "ObjRef", RefId = rob.Managed.InternalId },
            _ => new SerializedField { Kind = "Null" }
        };
    }

    public static void LoadInto(RealmDatabase db, Realm ownerRealm, string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var snap = JsonSerializer.Deserialize(bytes, RealmSnapshotJsonContext.Default.SerializedSnapshot);
        if (snap == null || snap.Format != "osuwasm-realm-v1")
            return;

        // Pass 1: instantiate all top-level RealmObjects and attach ManagedAccessors.
        var byId = new Dictionary<long, RealmObjectBase>();
        var pending = new List<(RealmObjectBase Obj, SerializedRow Row)>();

        foreach (var row in snap.Rows)
        {
            if (row.IsEmbedded)
                continue;

            var type = FindLoadedType(db, row.TypeName);
            if (type == null)
                continue;

            var helper = RealmDatabase.GetHelper(type);
            var instance = helper?.CreateInstance() as RealmObjectBase
                           ?? Activator.CreateInstance(type, nonPublic: true) as RealmObjectBase;
            if (instance == null)
                continue;

            long id = row.Id > 0 ? row.Id : db.AllocateInternalId();
            db.AdvanceInternalIdPast(id);

            var accessor = new ManagedAccessor
            {
                Database = db,
                OwnerRealm = ownerRealm,
                ObjectType = type,
                InternalId = id
            };
            instance.SetManagedAccessor(accessor, helper: null);
            db.GetTable(type).Add(instance);

            byId[accessor.InternalId] = instance;
            pending.Add((instance, row));
        }

        // Pass 2: populate scalar fields, primary keys, embedded objects, and lists.
        foreach (var (obj, row) in pending)
        {
            PopulateRow(db, ownerRealm, obj, row, byId);
        }
    }

    private static void PopulateRow(
        RealmDatabase db,
        Realm realm,
        RealmObjectBase obj,
        SerializedRow row,
        Dictionary<long, RealmObjectBase> byId)
    {
        var ma = obj.Managed!;
        string? pkProp = db.GetPrimaryKeyPropertyName(ma.ObjectType);

        foreach (var (fieldName, sf) in row.Fields)
        {
            RealmValue val = DeserializeField(db, realm, sf, byId);
            ma.Values[fieldName] = val;
            if (fieldName == pkProp && !val.IsNull)
            {
                ma.PrimaryKey = val;
                db.RegisterPrimaryKey(ma.ObjectType, val, obj);
            }
        }

        var props = ma.ObjectType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        foreach (var (listName, elems) in row.Lists)
        {
            PropertyInfo? prop = null;
            foreach (var p in props)
            {
                if (p.Name == listName ||
                    (p.GetCustomAttribute<MapToAttribute>() is MapToAttribute map && map.Mapping == listName))
                {
                    prop = p;
                    break;
                }
            }

            if (prop?.GetValue(obj) is not IList targetList)
                continue;

            Type? elemType = GetListElementType(targetList.GetType(), prop.PropertyType);
            foreach (var sf in elems)
            {
                try
                {
                    object? val = DeserializeField(db, realm, sf, byId).AsAny();
                    if (val == null)
                        continue;

                    object? converted = ConvertListElement(val, elemType);
                    if (converted != null)
                        targetList.Add(converted);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[OsuWasm.Realm] Skipping list element in {ma.ObjectType.Name}.{listName}: {ex.Message}");
                }
            }
        }
    }

    private static Type? GetListElementType(Type listType, Type propType)
    {
        if (propType.IsGenericType)
        {
            var args = propType.GetGenericArguments();
            if (args.Length == 1)
                return args[0];
        }

        if (listType.IsGenericType)
        {
            var args = listType.GetGenericArguments();
            if (args.Length == 1)
                return args[0];
        }

        foreach (var iface in listType.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IList<>))
                return iface.GetGenericArguments()[0];
        }

        return null;
    }

    private static object? ConvertListElement(object val, Type? targetType)
    {
        if (targetType == null || targetType.IsInstanceOfType(val))
            return val;

        var nonNullTarget = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (nonNullTarget.IsInstanceOfType(val))
            return val;

        if (nonNullTarget == typeof(int))
            return Convert.ToInt32(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(long))
            return Convert.ToInt64(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(short))
            return Convert.ToInt16(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(byte))
            return Convert.ToByte(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(sbyte))
            return Convert.ToSByte(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(ushort))
            return Convert.ToUInt16(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(uint))
            return Convert.ToUInt32(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(float))
            return Convert.ToSingle(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(double))
            return Convert.ToDouble(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(bool))
            return Convert.ToBoolean(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(string))
            return Convert.ToString(val, CultureInfo.InvariantCulture);
        if (nonNullTarget == typeof(Guid) && val is string gs && Guid.TryParse(gs, out var g))
            return g;
        if (nonNullTarget == typeof(DateTimeOffset) && val is string ds && DateTimeOffset.TryParse(ds, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto;

        return val;
    }

    private static RealmValue DeserializeField(
        RealmDatabase db,
        Realm realm,
        SerializedField sf,
        Dictionary<long, RealmObjectBase> byId)
    {
        switch (sf.Kind)
        {
            case "Bool":
                return new RealmValue(sf.Value == "true", RealmValueType.Bool);
            case "Int":
                return long.TryParse(sf.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)
                    ? new RealmValue(l, RealmValueType.Int)
                    : RealmValue.Null;
            case "Float":
                return float.TryParse(sf.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)
                    ? new RealmValue(f, RealmValueType.Float)
                    : RealmValue.Null;
            case "Double":
                return double.TryParse(sf.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                    ? new RealmValue(d, RealmValueType.Double)
                    : RealmValue.Null;
            case "String":
                return new RealmValue(sf.Value, RealmValueType.String);
            case "Data":
                return sf.Value != null
                    ? new RealmValue(Convert.FromBase64String(sf.Value), RealmValueType.Data)
                    : RealmValue.Null;
            case "Date":
                return DateTimeOffset.TryParse(sf.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                    ? new RealmValue(dto, RealmValueType.Date)
                    : RealmValue.Null;
            case "Guid":
                return Guid.TryParse(sf.Value, out var g)
                    ? new RealmValue(g, RealmValueType.Guid)
                    : RealmValue.Null;
            case "ObjRef":
                return byId.TryGetValue(sf.RefId, out var target)
                    ? new RealmValue(target, RealmValueType.Object)
                    : RealmValue.Null;
            case "Embedded" when sf.Embedded != null:
                var embType = FindLoadedType(db, sf.Embedded.TypeName);
                if (embType == null)
                    return RealmValue.Null;
                var helper = RealmDatabase.GetHelper(embType);
                var emb = helper?.CreateInstance() as RealmObjectBase
                          ?? Activator.CreateInstance(embType, nonPublic: true) as RealmObjectBase;
                if (emb == null)
                    return RealmValue.Null;
                var ma = new ManagedAccessor
                {
                    Database = db,
                    OwnerRealm = realm,
                    ObjectType = embType,
                    InternalId = db.AllocateInternalId()
                };
                emb.SetManagedAccessor(ma, helper: null);
                PopulateRow(db, realm, emb, sf.Embedded, byId);
                return new RealmValue(emb, RealmValueType.Object);
            default:
                return RealmValue.Null;
        }
    }

    private static Type? FindLoadedType(RealmDatabase db, string fullName)
    {
        var resolved = db.ResolveTypeByFullName(fullName);
        if (resolved != null)
            return resolved;

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(fullName, throwOnError: false);
            if (t != null)
                return t;
        }
        return null;
    }
}
