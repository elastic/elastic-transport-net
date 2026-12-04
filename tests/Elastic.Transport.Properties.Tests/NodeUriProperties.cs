// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>The endpoint's Uri is the node's Uri with the path, whether it was built or remembered from the last call on that node.</summary>
public class NodeUriProperties
{
	private static readonly string[] Hosts = ["10.0.0.1", "es-a.example.com", "localhost", "[::1]"];

	private static readonly Gen<string> Path = Gen.Frequency(
		(3, Gen.Const("/_bulk")),
		(3, Gen.Const("/idx/_search?q=a&size=10")),
		(2, Gen.Const("")),
		(2, Gen.Char.AlphaNumeric.Array[0, 10].Select(c => "/" + new string(c)))
	);

	[Test]
	public void AnEndpointsUriIsTheNodesUriWithThePathWhateverWasAskedBefore() =>
		Gen.Select(Gen.Int[0, Hosts.Length - 1], Gen.Int[1, 9200], Path.Array[1, 12]).Sample(
			(host, port, paths) =>
			{
				var node = new Node(new Uri($"http://{Hosts[host]}:{port}"));
				var path = new EndpointPath(HttpMethod.GET, "");
				foreach (var p in paths)
				{
					var endpoint = new Endpoint(path with { PathAndQuery = p }, node);

					_ = endpoint.Uri.Should().Be(new Uri(node.Uri, p), $"the Uri of '{p}' on {node.Uri} after {string.Join(" ", paths)}");
				}
			},
			iter: 3_000
		);

	[Test]
	public void TheSamePathOnTheSameNodeIsTheSameUri()
	{
		var node = new Node(new Uri("http://10.0.0.1:9200"));
		var path = new EndpointPath(HttpMethod.POST, "/idx/_bulk");

		var first = new Endpoint(path, node).Uri;
		var second = new Endpoint(path, node).Uri;
		var other = new Endpoint(path with { PathAndQuery = "/other" }, node).Uri;

		_ = second.Should().BeSameAs(first, "a client that indexes sends one path over and over");
		_ = other.Should().NotBeSameAs(first);
		_ = other.AbsolutePath.Should().Be("/other");
		_ = new Endpoint(path, node).Uri.AbsolutePath.Should().Be("/idx/_bulk", "a different path in between does not change what the first path means");
	}

	[Test]
	public async Task ConcurrentRequestsOnOneNodeEachGetTheirOwnPathsUri()
	{
		var node = new Node(new Uri("http://10.0.0.1:9200"));
		var wrong = await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(() =>
		{
			var bad = 0;
			for (var i = 0; i < 20_000; i++)
			{
				var p = (w + i) % 3 == 0 ? "/a" : "/b";
				if (new Endpoint(new EndpointPath(HttpMethod.GET, p), node).Uri.AbsolutePath != p)
					bad++;
			}
			return bad;
		})));

		_ = wrong.Sum().Should().Be(0);
	}
}
