// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO;
using System.Threading.Tasks;
using Elastic.Transport.Extensions;

namespace Elastic.Transport;

/// <summary>
/// A base class for implementing responses that access the raw response stream.
/// </summary>
public abstract class StreamResponseBase : TransportResponse, IDisposable
#if NETCOREAPP3_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
	, IAsyncDisposable
#endif
{
	/// <inheritdoc/>
	protected internal override bool LeaveOpen => true;

	/// <summary>
	/// The raw response stream from the HTTP layer.
	/// </summary>
	/// <remarks>
	/// <b>MUST</b> be disposed to release the underlying HTTP connection for reuse.
	/// </remarks>
	protected Stream Stream { get; }

	/// <summary>
	/// The MIME type of the response, if present.
	/// </summary>
	public string ContentType { get; }

	/// <summary>
	/// Indicates that the response has been disposed and it is not longer safe to access the stream.
	/// </summary>
	protected bool Disposed { get; private set; }

	/// <inheritdoc cref="StreamResponseBase"/>
	protected StreamResponseBase(Stream responseStream, string? contentType = null)
	{
		Verify.NotNull(responseStream);
		Stream = responseStream;
		ContentType = contentType ?? string.Empty;
	}

	/// <summary>
	/// Disposes the underlying stream.
	/// </summary>
	/// <param name="disposing"></param>
	protected virtual void Dispose(bool disposing)
	{
		if (!Disposed)
		{
			if (disposing)
			{
				Stream.Dispose();

				if (LinkedDisposables is not null)
				{
					foreach (var disposable in LinkedDisposables)
						disposable?.Dispose();
				}
			}

			Disposed = true;
		}
	}

	/// <summary>
	/// Disposes the underlying stream.
	/// </summary>
	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

#if NETCOREAPP3_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
	/// <summary>
	/// Releases the stream, and so the connection, without blocking a thread. Prefer <c>await using</c> where you can.
	/// </summary>
	protected virtual async ValueTask DisposeAsyncCore()
	{
		if (Disposed)
			return;

		await Stream.DisposeAsync().ConfigureAwait(false);

		if (LinkedDisposables is not null)
		{
			foreach (var disposable in LinkedDisposables)
				disposable?.Dispose();
		}
	}

	/// <inheritdoc cref="IAsyncDisposable.DisposeAsync"/>
	public async ValueTask DisposeAsync()
	{
		await DisposeAsyncCore().ConfigureAwait(false);
		Dispose(disposing: false);
		GC.SuppressFinalize(this);
	}
#endif
}
