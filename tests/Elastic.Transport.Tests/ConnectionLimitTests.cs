// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

public class ConnectionLimitTests
{
	/// <summary>
	/// Requests over a connection limit wait inside the HTTP handler, and a timeout there looks like a node that does not answer: it
	/// marked healthy nodes dead. Nothing is limited unless the user asks for it.
	/// </summary>
	[Test]
	public void ThereIsNoConnectionLimitUnlessOneIsSet()
	{
		_ = TransportConfiguration.DefaultConnectionLimit.Should().Be(int.MaxValue);
		_ = new TransportConfiguration(new Uri("http://localhost:9200")).ConnectionLimit.Should().Be(int.MaxValue);
		_ = new TransportConfiguration(new Uri("http://localhost:9200")) { ConnectionLimit = 5 }.ConnectionLimit.Should().Be(5);
	}
}
