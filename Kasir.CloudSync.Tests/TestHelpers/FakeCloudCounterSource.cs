using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Reconcile;

namespace Kasir.CloudSync.Tests.TestHelpers
{
    // Cloud side of CloudCounterReconciler: returns whatever the test sets, or throws like a
    // dropped link. Calls records the register id of every read, in order.
    public sealed class FakeCloudCounterSource : ICloudCounterSource
    {
        public CloudCounters Values { get; set; } = new CloudCounters();
        public bool Throw { get; set; }
        public List<string> Calls { get; } = new List<string>();

        public Task<CloudCounters> ReadAsync(string registerId, CancellationToken ct)
        {
            Calls.Add(registerId);
            if (Throw) throw new InvalidOperationException("simulated Supabase outage");
            return Task.FromResult(Values);
        }
    }
}
