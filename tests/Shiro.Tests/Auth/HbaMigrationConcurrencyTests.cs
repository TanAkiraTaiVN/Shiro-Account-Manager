#nullable enable
using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Shiro.Tests
{
    public class HbaMigrationConcurrencyTests
    {
        private static string CreateValidTestPkcs8()
        {
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return Convert.ToBase64String(ec.ExportPkcs8PrivateKey());
        }

        [Fact]
        public async Task HbaMigration_ConcurrentHasHbaBindingAndHbaPrivateKeyReads_NeverObserveMissingState()
        {
            string pkcs8 = CreateValidTestPkcs8();
            const int iterations = 40;
            const int readersPerIteration = 8;

            for (int iter = 0; iter < iterations; iter++)
            {
                var acc = new Account
                {
                    Username = $"ConcurrentHba_{iter}",
                    UserID = 7000 + iter
                };
                acc.Fields["HbaPrivateKey"] = pkcs8;

                using var startGate = new ManualResetEventSlim(false);
                var tasks = new Task<(bool HasBinding, string Key)>[readersPerIteration];
                for (int i = 0; i < readersPerIteration; i++)
                {
                    bool readBindingFirst = (i & 1) == 0;
                    tasks[i] = Task.Run(() =>
                    {
                        startGate.Wait();
                        if (readBindingFirst)
                        {
                            bool hasBinding = acc.HasHbaBinding;
                            string key = acc.HbaPrivateKey;
                            return (hasBinding, key);
                        }
                        else
                        {
                            string key = acc.HbaPrivateKey;
                            bool hasBinding = acc.HasHbaBinding;
                            return (hasBinding, key);
                        }
                    });
                }

                startGate.Set();
                var results = await Task.WhenAll(tasks);

                Assert.All(results, r =>
                {
                    Assert.True(r.HasBinding);
                    Assert.Equal(pkcs8, r.Key);
                });
                Assert.False(acc.Fields.ContainsKey("HbaPrivateKey"));
            }
        }
    }
}
