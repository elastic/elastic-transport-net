// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using AwesomeAssertions;

namespace Elastic.Transport.Tests;

public class InstantiationsTests
{
	public class A
	{
	}

	[Test]
	public void SerializableMultiJson()
	{
		var p = PostData.MultiJson([new A()]);
		_ = p.Type.Should().Be(PostType.EnumerableOfObject);
	}

	[Test]
	public void StringMultiJson()
	{
		var p = PostData.MultiJson([""]);
		_ = p.Type.Should().Be(PostType.EnumerableOfString);
	}

	[Test]
	public void ObjectMultiJson()
	{
		var p = PostData.MultiJson(new object[] { new A() });
		_ = p.Type.Should().Be(PostType.EnumerableOfObject);
	}
}
