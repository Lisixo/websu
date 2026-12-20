namespace Realms
{
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class WovenAssemblyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class WovenAttribute : Attribute
    {
        public Type HelperType { get; }

        public WovenAttribute(Type helperType)
        {
            HelperType = helperType;
        }
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class WovenPropertyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class PrimaryKeyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class IndexedAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class RequiredAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Class)]
    public sealed class IgnoredAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Class)]
    public sealed class MapToAttribute : Attribute
    {
        public string Mapping { get; }

        public MapToAttribute(string mapping)
        {
            Mapping = mapping;
        }
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class BacklinkAttribute : Attribute
    {
        public string Property { get; }

        public BacklinkAttribute(string property)
        {
            Property = property;
        }
    }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
    public sealed class PreserveAttribute : Attribute
    {
        public bool AllMembers { get; }
        public bool Conditional { get; }

        public PreserveAttribute()
        {
        }

        public PreserveAttribute(bool allMembers, bool conditional)
        {
            AllMembers = allMembers;
            Conditional = conditional;
        }
    }
}

namespace Realms.Exceptions
{
    public class RealmException : Exception
    {
        public RealmException()
        {
        }

        public RealmException(string message)
            : base(message)
        {
        }

        public RealmException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}

namespace Realms.Weaving
{
    public interface IRealmObjectHelper
    {
        IRealmObjectBase CreateInstance();
        void CopyToRealm(IRealmObjectBase instance, bool update, bool skipDefaults);
        bool TryGetPrimaryKeyValue(IRealmObjectBase instance, out RealmValue value);
        ManagedAccessor CreateAccessor();
    }
}

namespace Realms.Schema
{
    public sealed class ObjectSchema
    {
        public string Name { get; }
        public int Count => Properties.Count;
        internal IReadOnlyDictionary<string, Type> Properties { get; }

        internal ObjectSchema(string name, IReadOnlyDictionary<string, Type> properties)
        {
            Name = name;
            Properties = properties;
        }

        public bool TryFindProperty(string name, out Type? propertyType)
            => Properties.TryGetValue(name, out propertyType);
    }

    public sealed class RealmSchema : IEnumerable<ObjectSchema>
    {
        private static readonly HashSet<Type> defaultTypes = [];
        private readonly Dictionary<string, ObjectSchema> schemas = new(StringComparer.Ordinal);

        public int Count => schemas.Count;

        internal void Register(Type type)
        {
            string name = type.Name;
            if (Attribute.GetCustomAttribute(type, typeof(MapToAttribute)) is MapToAttribute map && !string.IsNullOrEmpty(map.Mapping))
                name = map.Mapping;

            if (schemas.ContainsKey(name))
                return;

            var props = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (var p in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                props[p.Name] = p.PropertyType;

            schemas[name] = new ObjectSchema(name, props);
        }

        public static void AddDefaultTypes(IEnumerable<Type> types)
        {
            foreach (var t in types)
                defaultTypes.Add(t);
        }

        internal static IEnumerable<Type> DefaultTypes => defaultTypes;

        public bool TryFindObjectSchema(string name, out ObjectSchema schema)
            => schemas.TryGetValue(name, out schema!);

        public IEnumerator<ObjectSchema> GetEnumerator() => schemas.Values.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
