// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Transport;

/// <summary>
/// Describes the type of data the user wants transmit over the transport
/// </summary>
public enum PostType
{
	/// <summary>
	/// A raw array of <see cref="byte"/>'s to be send over the wire
	/// <para>Instantiate using <see cref="PostData.Bytes"/></para>
	/// </summary>
	ByteArray,
#if !NETSTANDARD2_0 && !NETFRAMEWORK
	/// <summary>
	/// An instance of <see cref="ReadOnlyMemory{T}"/> where T is byte
	/// <para>Instantiate using <see cref="PostData.ReadOnlyMemory"/></para>
	/// </summary>
	ReadOnlyMemory,
#endif
	/// <summary>
	/// An instance of <see cref="string"/>
	/// <para>Instantiate using <see cref="PostData.String"/></para>
	/// </summary>
	LiteralString,

	/// <summary>
	/// An instance of a user provided value to be serialized by <see cref="Serializer"/>
	/// <para>Instantiate using <see cref="PostData.Serializable{T}(T)"/></para>
	/// </summary>
	Serializable,

	/// <summary>
	/// An enumerable of <see cref="string"/> this will be serialized using ndjson multiline syntax
	/// <para>Instantiate using <see cref="PostData.MultiJson(System.Collections.Generic.IEnumerable{string})"/></para>
	/// </summary>
	EnumerableOfString,

	/// <summary>
	/// An enumerable of <see cref="object"/> this will be serialized using ndjson multiline syntax
	/// <para>Instantiate using <see cref="PostData.MultiJson{T}(System.Collections.Generic.IEnumerable{T})"/></para>
	/// </summary>
	EnumerableOfObject,

	/// <summary>
	/// The user provided a delegate to write the instance on <see cref="PostData"/> manually and directly
	/// <para>Instantiate using <see cref="PostData.StreamHandler{T}"/></para>
	/// </summary>
	StreamHandler,
#if NET10_0_OR_GREATER
	/// <summary>
	/// The user provided a delegate to write the instance using a <see cref="System.IO.Pipelines.PipeWriter"/>
	/// <para>Instantiate using <see cref="PostData.PipeWriter{T}"/></para>
	/// </summary>
	Pipe,
#endif
#if !NETSTANDARD2_0 && !NETFRAMEWORK
	/// <summary>
	/// An instance of <see cref="System.Buffers.ReadOnlySequence{T}"/> where T is byte, written segment by segment
	/// <para>Instantiate using <see cref="PostData.ReadOnlySequence"/></para>
	/// </summary>
	ReadOnlySequence,
#endif
}

internal static class PostTypeExtensions
{
	public static string ToStringFast(this PostType postType) => postType switch
	{
		PostType.ByteArray => nameof(PostType.ByteArray),
		PostType.LiteralString => nameof(PostType.LiteralString),
		PostType.Serializable => nameof(PostType.Serializable),
		PostType.EnumerableOfString => nameof(PostType.EnumerableOfString),
		PostType.EnumerableOfObject => nameof(PostType.EnumerableOfObject),
		PostType.StreamHandler => nameof(PostType.StreamHandler),
#if !NETSTANDARD2_0 && !NETFRAMEWORK
		PostType.ReadOnlyMemory => nameof(PostType.ReadOnlyMemory),
#endif
#if NET10_0_OR_GREATER
		PostType.Pipe => nameof(PostType.Pipe),
#endif
#if !NETSTANDARD2_0 && !NETFRAMEWORK
		PostType.ReadOnlySequence => nameof(PostType.ReadOnlySequence),
#endif
		_ => throw new ArgumentOutOfRangeException(nameof(postType), postType, null)
	};
}
