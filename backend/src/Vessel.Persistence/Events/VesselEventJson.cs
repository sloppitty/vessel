using System.Text.Json;
using Vessel.Application.Events;

namespace Vessel.Persistence.Events;

/// <summary>The one event serialization policy (<see cref="VesselEventSerialization"/>): web casing, and an absent value is an explicit null.</summary>
public static class VesselEventJson
{
    public static readonly JsonSerializerOptions Options = VesselEventSerialization.Options;

    public static JsonElement Element<T>(T value) => VesselEventSerialization.Element(value);
}
