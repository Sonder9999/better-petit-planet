using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace BetterPetitPlanet.GameTask.Common;

internal static class DirectMlSessionFactory
{
    internal static InferenceSession Create(string path, int preferred, ILogger? logger,
        Func<InferenceSession, bool> warmup, TimeSpan timeout, out bool accelerated)
    {
        var session = TryAdapters(preferred, device =>
        {
            using var options = new SessionOptions
            {
                EnableMemoryPattern = false,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            options.AppendExecutionProvider_DML(device);
            // Some drivers accept provider registration but fail when the graph is compiled.
            return new InferenceSession(path, options);
        }, logger, out int adapter);

        if (session is not null)
        {
            var probe = Task.Run(() => warmup(session));
            try
            {
                if (probe.Wait(timeout) && probe.Result)
                {
                    logger?.LogInformation("DirectML ready on adapter {DeviceId} for {Model}", adapter, path);
                    accelerated = true;
                    return session;
                }
            }
            catch (AggregateException ex)
            {
                logger?.LogWarning(ex.GetBaseException(), "DirectML warmup failed on adapter {DeviceId}", adapter);
            }
            // A timed-out Run still owns its native session until the worker finishes.
            _ = probe.ContinueWith(completed =>
            {
                _ = completed.Exception;
                session.Dispose();
            }, TaskScheduler.Default);
        }

        logger?.LogWarning("Using CPU for {Model} after DirectML initialization or warmup failed", path);
        accelerated = false;
        using var cpuOptions = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
        };
        return new InferenceSession(path, cpuOptions);
    }

    internal static T? TryAdapters<T>(int preferred, Func<int, T> create, ILogger? logger, out int adapter)
        where T : class
    {
        foreach (int device in new[] { preferred, 0, 1, 2, 3 }.Distinct())
        {
            try
            {
                adapter = device;
                return create(device);
            }
            catch (Exception ex)
            {
                logger?.LogWarning("DirectML adapter {DeviceId} failed: {Message}", device, ex.Message);
            }
        }
        adapter = -1;
        return null;
    }
}
