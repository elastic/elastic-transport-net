// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Transport;

internal class VoidResponseBuilder : TypedResponseBuilder<VoidResponse>
{
	// A response carries the details of its own call, which the factory assigns after the builder returns: it cannot be one instance
	// shared by every request. Only the empty body is shared.
	private static VoidResponse Create() => new() { Body = VoidResponse.Default.Body };

	protected override VoidResponse Build(
		ApiCallDetails apiCallDetails,
		BoundConfiguration boundConfiguration,
		Stream responseStream,
		string contentType,
		long contentLength
	) => Create();

	protected override ValueTask<VoidResponse> BuildAsync(
		ApiCallDetails apiCallDetails,
		BoundConfiguration boundConfiguration,
		Stream responseStream,
		string contentType,
		long contentLength,
		CancellationToken cancellationToken = default
	) => new ValueTask<VoidResponse>(Create());
}
