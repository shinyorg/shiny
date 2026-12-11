using System.Text.Json.Serialization;

namespace Shiny.TrimTests;


[JsonSerializable(typeof(string))]
partial class TrimTestJsonContext : JsonSerializerContext;
