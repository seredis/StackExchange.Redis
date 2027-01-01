using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RESPite.Benchmark;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Options.Usage);
            return 2;
        }

        if (options.Help)
        {
            Console.WriteLine(Options.Usage);
            return 0;
        }

        try
        {
            List<BenchTest> tests;
            if (options.Custom is not null)
            {
#if NEWCORE
                tests = [Tests.Custom(options)];
#else
                throw new ArgumentException("custom commands need a v4 build");
#endif
            }
            else
            {
                tests = Tests.Create(options).FindAll(t => options.ShouldRun(t.Name));
                if (tests.Count == 0) throw new ArgumentException("-t selected no tests");
            }

            await using var bench = await Bench.CreateAsync(options).ConfigureAwait(false);
            Report.Banner(options, bench);
            do
            {
                foreach (var test in tests)
                {
                    var result = await bench.RunAsync(test).ConfigureAwait(false);
                    if (result is null)
                    {
                        Console.Error.WriteLine($"{test.Name}: not available for --api {options.Api.ToString().ToLowerInvariant()}");
                        continue;
                    }

                    Report.Write(options, result);
                }

                if (!options.Keep) await bench.CleanupAsync().ConfigureAwait(false);
            }
            while (options.Loop);

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            for (var e = ex; e is not null; e = e.InnerException)
            {
                Console.Error.WriteLine($"{e.GetType().Name}: {e.Message}");
                Console.Error.WriteLine(e.StackTrace);
            }

            return 1;
        }
    }
}
