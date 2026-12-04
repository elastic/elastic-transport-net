// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Transport.HttpBenchmarks;

// serve: a Kestrel server on 127.0.0.1:19200 and up whose nodes answer as a VirtualizedCluster says
// load:  the transport and a raw HttpClient against it, one case after another, at several concurrencies
return args.Length > 0 && args[0] == "serve" ? await VirtualClusterServer.RunAsync() : await LoadRunner.RunAsync();
