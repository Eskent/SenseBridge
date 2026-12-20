using BenchmarkDotNet.Running;
using SenseBridge.Benchmarks;

BenchmarkRunner.Run<ProtocolBenchmarks>(args: args);
