using System.Globalization;

namespace Realms;

public enum RealmValueType
{
    Null = 0,
    Int = 1,
    Bool = 2,
    String = 3,
    Data = 4,
    Date = 5,
    Float = 6,
    Double = 7,
    Object = 8,
    Guid = 9
}

public readonly struct RealmValue : IEquatable<RealmValue>
{
    internal object? RawValue { get; }
    public RealmValueType Type { get; }

    internal RealmValue(object? rawValue, RealmValueType type)
    {
        RawValue = rawValue;
        Type = rawValue == null ? RealmValueType.Null : type;
    }

    public static RealmValue Null => default;

    public bool IsNull => Type == RealmValueType.Null || RawValue == null;

    public object? AsAny() => RawValue;

    public static implicit operator RealmValue(bool val) => new(val, RealmValueType.Bool);
    public static implicit operator RealmValue(char val) => new((long)val, RealmValueType.Int);
    public static implicit operator RealmValue(byte val) => new((long)val, RealmValueType.Int);
    public static implicit operator RealmValue(short val) => new((long)val, RealmValueType.Int);
    public static implicit operator RealmValue(int val) => new((long)val, RealmValueType.Int);
    public static implicit operator RealmValue(long val) => new(val, RealmValueType.Int);
    public static implicit operator RealmValue(float val) => new(val, RealmValueType.Float);
    public static implicit operator RealmValue(double val) => new(val, RealmValueType.Double);
    public static implicit operator RealmValue(string? val) => val == null ? Null : new(val, RealmValueType.String);
    public static implicit operator RealmValue(byte[]? val) => val == null ? Null : new(val, RealmValueType.Data);
    public static implicit operator RealmValue(DateTimeOffset val) => new(val, RealmValueType.Date);
    public static implicit operator RealmValue(Guid val) => new(val, RealmValueType.Guid);
    public static implicit operator RealmValue(RealmObjectBase? val) => val == null ? Null : new(val, RealmValueType.Object);

    public static implicit operator RealmValue(bool? val) => val.HasValue ? new(val.Value, RealmValueType.Bool) : Null;
    public static implicit operator RealmValue(char? val) => val.HasValue ? new((long)val.Value, RealmValueType.Int) : Null;
    public static implicit operator RealmValue(byte? val) => val.HasValue ? new((long)val.Value, RealmValueType.Int) : Null;
    public static implicit operator RealmValue(short? val) => val.HasValue ? new((long)val.Value, RealmValueType.Int) : Null;
    public static implicit operator RealmValue(int? val) => val.HasValue ? new((long)val.Value, RealmValueType.Int) : Null;
    public static implicit operator RealmValue(long? val) => val.HasValue ? new(val.Value, RealmValueType.Int) : Null;
    public static implicit operator RealmValue(float? val) => val.HasValue ? new(val.Value, RealmValueType.Float) : Null;
    public static implicit operator RealmValue(double? val) => val.HasValue ? new(val.Value, RealmValueType.Double) : Null;
    public static implicit operator RealmValue(DateTimeOffset? val) => val.HasValue ? new(val.Value, RealmValueType.Date) : Null;
    public static implicit operator RealmValue(Guid? val) => val.HasValue ? new(val.Value, RealmValueType.Guid) : Null;

    public static explicit operator bool(RealmValue val) => val.RawValue is bool b ? b : (val.RawValue != null && Convert.ToBoolean(val.RawValue, CultureInfo.InvariantCulture));
    public static explicit operator char(RealmValue val) => val.RawValue is long l ? (char)l : (val.RawValue is char c ? c : (val.RawValue != null ? Convert.ToChar(val.RawValue, CultureInfo.InvariantCulture) : '\0'));
    public static explicit operator byte(RealmValue val) => val.RawValue is long l ? (byte)l : (val.RawValue is byte b ? b : (val.RawValue != null ? Convert.ToByte(val.RawValue, CultureInfo.InvariantCulture) : (byte)0));
    public static explicit operator short(RealmValue val) => val.RawValue is long l ? (short)l : (val.RawValue is short s ? s : (val.RawValue != null ? Convert.ToInt16(val.RawValue, CultureInfo.InvariantCulture) : (short)0));
    public static explicit operator int(RealmValue val) => val.RawValue is long l ? (int)l : (val.RawValue is int i ? i : (val.RawValue != null ? Convert.ToInt32(val.RawValue, CultureInfo.InvariantCulture) : 0));
    public static explicit operator long(RealmValue val) => val.RawValue is long l ? l : (val.RawValue != null ? Convert.ToInt64(val.RawValue, CultureInfo.InvariantCulture) : 0L);
    public static explicit operator float(RealmValue val) => val.RawValue is float f ? f : (val.RawValue != null ? Convert.ToSingle(val.RawValue, CultureInfo.InvariantCulture) : 0f);
    public static explicit operator double(RealmValue val) => val.RawValue is double d ? d : (val.RawValue != null ? Convert.ToDouble(val.RawValue, CultureInfo.InvariantCulture) : 0.0);
    public static explicit operator string?(RealmValue val) => val.RawValue as string ?? val.RawValue?.ToString();
    public static explicit operator byte[]?(RealmValue val) => val.RawValue as byte[];
    public static explicit operator DateTimeOffset(RealmValue val) => val.RawValue is DateTimeOffset dto ? dto : default;
    public static explicit operator Guid(RealmValue val) => val.RawValue is Guid g ? g : (val.RawValue is string s && Guid.TryParse(s, out var parsed) ? parsed : Guid.Empty);
    public static explicit operator RealmObjectBase?(RealmValue val) => val.RawValue as RealmObjectBase;

    public static explicit operator bool?(RealmValue val) => val.IsNull ? null : (bool)val;
    public static explicit operator char?(RealmValue val) => val.IsNull ? null : (char)val;
    public static explicit operator byte?(RealmValue val) => val.IsNull ? null : (byte)val;
    public static explicit operator short?(RealmValue val) => val.IsNull ? null : (short)val;
    public static explicit operator int?(RealmValue val) => val.IsNull ? null : (int)val;
    public static explicit operator long?(RealmValue val) => val.IsNull ? null : (long)val;
    public static explicit operator float?(RealmValue val) => val.IsNull ? null : (float)val;
    public static explicit operator double?(RealmValue val) => val.IsNull ? null : (double)val;
    public static explicit operator DateTimeOffset?(RealmValue val) => val.IsNull ? null : (DateTimeOffset)val;
    public static explicit operator Guid?(RealmValue val) => val.IsNull ? null : (Guid)val;

    public bool Equals(RealmValue other)
    {
        if (IsNull && other.IsNull)
            return true;
        if (IsNull || other.IsNull)
            return false;

        if (RawValue is byte[] b1 && other.RawValue is byte[] b2)
            return b1.AsSpan().SequenceEqual(b2);

        if (RawValue is long l1 && other.RawValue is long l2)
            return l1 == l2;

        return Equals(RawValue, other.RawValue);
    }

    public override bool Equals(object? obj) => obj is RealmValue other && Equals(other);

    public override int GetHashCode()
    {
        if (IsNull || RawValue == null)
            return 0;
        if (RawValue is byte[] b)
            return b.Length > 0 ? HashCode.Combine(b.Length, b[0]) : 1;
        return RawValue.GetHashCode();
    }

    public static bool operator ==(RealmValue left, RealmValue right) => left.Equals(right);
    public static bool operator !=(RealmValue left, RealmValue right) => !left.Equals(right);

    public override string ToString() => IsNull ? "null" : (RawValue?.ToString() ?? string.Empty);
}

public readonly struct QueryArgument
{
    internal RealmValue Value { get; }

    private QueryArgument(RealmValue value) => Value = value;

    public static implicit operator QueryArgument(char value) => new((int)value);
    public static implicit operator QueryArgument(byte value) => new((int)value);
    public static implicit operator QueryArgument(short value) => new((int)value);
    public static implicit operator QueryArgument(int value) => new(value);
    public static implicit operator QueryArgument(long value) => new(value);
    public static implicit operator QueryArgument(float value) => new(value);
    public static implicit operator QueryArgument(double value) => new(value);
    public static implicit operator QueryArgument(bool value) => new(value);
    public static implicit operator QueryArgument(DateTimeOffset value) => new(value);
    public static implicit operator QueryArgument(Guid value) => new(value);

    public static implicit operator QueryArgument(char? value) => new(value);
    public static implicit operator QueryArgument(byte? value) => new(value);
    public static implicit operator QueryArgument(short? value) => new(value);
    public static implicit operator QueryArgument(int? value) => new(value);
    public static implicit operator QueryArgument(long? value) => new(value);
    public static implicit operator QueryArgument(float? value) => new(value);
    public static implicit operator QueryArgument(double? value) => new(value);
    public static implicit operator QueryArgument(bool? value) => new(value);
    public static implicit operator QueryArgument(DateTimeOffset? value) => new(value);
    public static implicit operator QueryArgument(Guid? value) => new(value);

    public static implicit operator QueryArgument(string? value) => new(value);
    public static implicit operator QueryArgument(byte[]? value) => new(value);
    public static implicit operator QueryArgument(RealmObjectBase? value) => new(value);
    public static implicit operator QueryArgument(RealmValue value) => new(value);

    public override string ToString() => Value.ToString();
}
