---
navigation_title: Serialization
---

# Serialization

The transport serializes request bodies and deserializes response bodies through one `Serializer`. The default serializer uses `System.Text.Json`, and you can replace it or tune it.

## Where the serializer runs

- `PostData.Serializable<T>` and `PostData.MultiJson` serialize with it. See [request bodies](request-bodies.md).
- The built-in response types parse with `System.Text.Json` directly: `JsonResponse` builds a `JsonNode`, and the string and byte responses do not parse at all.
- A [response builder](reading-responses.md#build-a-typed-response) of your own can call `Serializer.Deserialize` and `DeserializeAsync`.

A call that sends and receives raw strings or bytes does not use the serializer.

## The default serializer

The default serializer is a `System.Text.Json` serializer that ignores `null` properties on write. It knows how to read the Elasticsearch error format, so a failed call can fill `ElasticsearchServerError`. Property names match case-sensitively, as in `System.Text.Json` by default. Annotate your types with `[JsonPropertyName]`, or set a naming policy as shown next. You do not configure the serializer unless you want something different.

## Use your own types and options

Subclass `SystemTextJsonSerializer` and give it an options provider. `TransportSerializerOptionsProvider` takes converters and a callback that changes the `JsonSerializerOptions`.

```csharp
public sealed class AppSerializer : SystemTextJsonSerializer
{
    public AppSerializer() : base(new TransportSerializerOptionsProvider(
        bakedInConverters: [],
        userProvidedConverters: null,
        mutateOptions: options =>
        {
            options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.TypeInfoResolver = AppJsonContext.Default;
        })) { }
}

var transport = new DistributedTransport(new TransportConfiguration(pool, serializer: new AppSerializer()));
```

## Native AOT and trimming

Reflection-based serialization does not work in a trimmed or native AOT application. Use a source-generated `JsonSerializerContext` and register the types that you send and receive.

```csharp
[JsonSerializable(typeof(Document))]
[JsonSerializable(typeof(Document[]))]
internal partial class AppJsonContext : JsonSerializerContext;
```

Then pass the type information to the calls that serialize:

```csharp
var body = PostData.Serializable(document, AppJsonContext.Default.Document);
```

::::{warning}
In an AOT build, a type that is not in your context serializes as empty JSON without an error. Register every type that crosses the transport, and prefer the `PostData.Serializable<T>(T, JsonTypeInfo<T>)` overload because it fails to compile when the type information is missing.
::::

The `JsonResponse` and `ElasticsearchJsonResponse` types, and the string, byte, stream and void responses, need no registration. The repository's `PublishAot` example (`examples/transport-aot-example`) publishes without warnings.

## Write your own serializer

When you need a different format or library, derive from `Serializer` and implement the eight members: sync and async `Serialize` and `Deserialize`, each in a generic and a `Type` form. Pass an instance to the `TransportConfiguration` constructor.
