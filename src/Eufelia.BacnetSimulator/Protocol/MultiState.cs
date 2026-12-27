using Eufelia.Core.Device;
using Eufelia.Core.Protocol;

namespace Eufelia.FieldNode.Protocol;

/// <summary>
/// The wire form of multi-state objects. A <see cref="BacnetObject"/> holds the state as a number and sends REAL.
/// These objects use an unsigned state from 1, and have no units, limits or COV increment.
/// </summary>
internal static class MultiState
{
    public static bool IsMultiState(this ObjectType type) =>
        type is ObjectType.MultiStateInput or ObjectType.MultiStateOutput or ObjectType.MultiStateValue;

    public static bool IsState(this BacnetObject point, double value) =>
        value >= 1 && value <= point.Maximum && value == Math.Floor(value);

    private static List<PropertyId> Properties(BacnetObject point, string[]? text)
    {
        List<PropertyId> list = [.. point.PropertyList().Except(
            [PropertyId.Units, PropertyId.CovIncrement, PropertyId.MinPresValue, PropertyId.MaxPresValue]), PropertyId.NumberOfStates];
        if (text != null) list.Add(PropertyId.StateText);
        return list;
    }

    public static List<BacnetValue> Read(BacnetObject point, string[]? text, PropertyId property, uint? index)
    {
        if (!Properties(point, text).Contains(property)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.UnknownProperty);
        if (property == PropertyId.StateText)
            return index switch
            {
                null => [.. text!.Select(BacnetValue.Text)],
                0 => [BacnetValue.Unsigned((uint)text!.Length)],
                var i when i <= text!.Length => [BacnetValue.Text(text[(int)i - 1])],
                _ => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidArrayIndex)
            };
        if (property == PropertyId.NumberOfStates)
            return index == null ? [BacnetValue.Unsigned((uint)point.Maximum)]
                : throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        var values = point.Read(property, index);
        return property is PropertyId.PresentValue or PropertyId.RelinquishDefault or PropertyId.PriorityArray
            ? [.. values.Select(v => v.Value is float state ? BacnetValue.Unsigned((uint)state) : v)] : values;
    }

    public static ReadResult ReadMany(BacnetObject point, string[]? text, ReadSpec spec)
    {
        List<PropertyResult> results = [];
        foreach (var asked in spec.Properties)
        {
            IEnumerable<PropertyReference> references = asked.Property is PropertyId.All or PropertyId.Required or PropertyId.Optional
                ? Properties(point, text).Where(p => asked.Property == PropertyId.All ||
                    (p is PropertyId.Description or PropertyId.Reliability or PropertyId.StateText) == (asked.Property == PropertyId.Optional))
                    .Select(p => new PropertyReference(p))
                : [asked];
            foreach (var p in references)
            {
                try { results.Add(new(p.Property, p.Index, Read(point, text, p.Property, p.Index), null)); }
                catch (BacnetErrorException e) { results.Add(new(p.Property, p.Index, null, (e.Class, e.Code))); }
            }
        }
        return new(point.Id, results);
    }

    /// <summary>The same write in the form that <see cref="BacnetObject.Write"/> takes. It still checks the range.</summary>
    public static WritePropertyRequest Decode(BacnetObject point, string[]? text, WritePropertyRequest request)
    {
        if (request.Property == PropertyId.OutOfService) return request;
        if (request.Property is not (PropertyId.PresentValue or PropertyId.RelinquishDefault))
            throw new BacnetErrorException(ErrorClass.Property,
                Properties(point, text).Contains(request.Property) ? ErrorCode.WriteAccessDenied : ErrorCode.UnknownProperty);
        return request.Values switch
        {
            [{ IsNull: true }] => request,
            [{ Tag: BacnetTag.Unsigned, Value: uint state }] => request with { Values = [BacnetValue.Real(state)] },
            _ => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidDataType)
        };
    }
}
