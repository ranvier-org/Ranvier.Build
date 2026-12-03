using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace ChildProbe;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.Out.NewLine = "\n";
        Console.Error.NewLine = "\n";

        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: ChildProbe <echo-args|streams|env|stdin-echo|interactive-echo|ansi|sleep-with-child> [args...]");
            return 2;
        }

        switch (args[0])
        {
            case "--interactive-echo":
            case "interactive-echo":
            {
                Console.Out.WriteLine("probe-ready:" + Environment.CurrentDirectory);
                Console.Out.Flush();
                var sb = new StringBuilder();

                // A Unix PTY carries bytes. Console.ReadKey can interpret Escape followed by
                // another byte as a modified key, losing the literal Escape under test.
                if (OperatingSystem.IsWindows() && !Console.IsInputRedirected)
                {
                    while (true)
                    {
                        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                        if (key.Key == ConsoleKey.Enter)
                        {
                            string line = sb.ToString();
                            sb.Clear();
                            Console.Out.WriteLine();
                            Console.Out.WriteLine("probe>" + line);
                            Console.Out.Flush();
                            if (string.Equals(line, "exit", StringComparison.Ordinal))
                            {
                                return 0;
                            }
                        }
                        else if (key.Key == ConsoleKey.Escape)
                        {
                            sb.Append("<ESC>");
                            Console.Out.Write("<ESC>");
                            Console.Out.Flush();
                        }
                        else if (key.KeyChar != '\0')
                        {
                            sb.Append(key.KeyChar);
                            Console.Out.Write(key.KeyChar);
                            Console.Out.Flush();
                        }
                    }
                }
                else
                {
                    using Stream stdin = Console.OpenStandardInput();
                    Decoder decoder = Encoding.UTF8.GetDecoder();
                    byte[] raw = new byte[256];
                    char[] chars = new char[256];
                    bool lastWasCr = false;

                    while (true)
                    {
                        int n = stdin.Read(raw, 0, raw.Length);
                        if (n <= 0)
                        {
                            if (sb.Length > 0)
                            {
                                Console.Out.WriteLine("probe>" + sb);
                                Console.Out.Flush();
                            }

                            return 0;
                        }

                        int charCount = decoder.GetChars(raw, 0, n, chars, 0, flush: false);
                        for (int i = 0; i < charCount; i++)
                        {
                            char ch = chars[i];
                            if (ch == '\r')
                            {
                                lastWasCr = true;
                                string line = sb.ToString();
                                sb.Clear();
                                Console.Out.WriteLine("probe>" + line);
                                Console.Out.Flush();
                                if (string.Equals(line, "exit", StringComparison.Ordinal))
                                {
                                    return 0;
                                }
                            }
                            else if (ch == '\n')
                            {
                                if (lastWasCr)
                                {
                                    lastWasCr = false;
                                }
                                else
                                {
                                    string line = sb.ToString();
                                    sb.Clear();
                                    Console.Out.WriteLine("probe>" + line);
                                    Console.Out.Flush();
                                    if (string.Equals(line, "exit", StringComparison.Ordinal))
                                    {
                                        return 0;
                                    }
                                }
                            }
                            else if (ch == '\u001b')
                            {
                                lastWasCr = false;
                                sb.Append("<ESC>");
                                Console.Out.Write("<ESC>");
                                Console.Out.Flush();
                            }
                            else
                            {
                                lastWasCr = false;
                                sb.Append(ch);
                                Console.Out.Write(ch);
                                Console.Out.Flush();
                            }
                        }
                    }
                }
            }

            case "echo-args":
            {
                int count = args.Length - 1;
                Console.Out.WriteLine(count.ToString(CultureInfo.InvariantCulture));
                for (int i = 1; i < args.Length; i++)
                {
                    Console.Out.WriteLine(args[i]);
                }

                Console.Out.Flush();
                return 0;
            }

            case "streams":
            {
                if (args.Length < 4)
                {
                    Console.Error.WriteLine("Usage: ChildProbe streams <out> <err> <code>");
                    return 2;
                }

                string stdoutText = args[1];
                string stderrText = args[2];
                int exitCode = int.Parse(args[3], CultureInfo.InvariantCulture);

                if (stdoutText.Length > 0)
                {
                    Console.Out.WriteLine(stdoutText);
                    Console.Out.Flush();
                }

                if (stderrText.Length > 0)
                {
                    Console.Error.WriteLine(stderrText);
                    Console.Error.Flush();
                }

                return exitCode;
            }

            case "env":
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: ChildProbe env <key>");
                    return 2;
                }

                string value = Environment.GetEnvironmentVariable(args[1]) ?? string.Empty;
                Console.Out.WriteLine(value);
                Console.Out.Flush();
                return 0;
            }

            case "stdin-echo":
            {
                using Stream stdin = Console.OpenStandardInput();
                using Stream stdout = Console.OpenStandardOutput();
                stdin.CopyTo(stdout);
                stdout.Flush();
                return 0;
            }

            case "ansi":
            {
                Console.Out.WriteLine("\u001b[32mgreen\u001b[0m plain \u001b[1;31mbold-red\u001b[0m");
                Console.Out.Flush();
                return 0;
            }

            case "sleep-with-child":
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: ChildProbe sleep-with-child <ms>");
                    return 2;
                }

                int ms = int.Parse(args[1], CultureInfo.InvariantCulture);
                int clampedMs = ms < 0 ? 120_000 : ms;

                string processPath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Environment.ProcessPath is unavailable.");

                var psi = new ProcessStartInfo(processPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = false,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false,
                };

                string hostName = Path.GetFileNameWithoutExtension(processPath);
                if (string.Equals(hostName, "dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ChildProbe.dll"));
                }

                int grandchildHoldMs = Math.Max(clampedMs, 120_000);
                psi.ArgumentList.Add("hold-stdout");
                psi.ArgumentList.Add(grandchildHoldMs.ToString(CultureInfo.InvariantCulture));

                using Process child = Process.Start(psi)
                    ?? throw new InvalidOperationException("Failed to start ChildProbe grandchild.");

                Console.Out.WriteLine(child.Id.ToString(CultureInfo.InvariantCulture));
                Console.Out.Flush();
                Thread.Sleep(clampedMs);
                return 0;
            }

            case "hold-stdout":
            {
                int ms = args.Length >= 2
                    ? int.Parse(args[1], CultureInfo.InvariantCulture)
                    : 120_000;
                int clampedMs = ms < 0 ? 120_000 : ms;

                using Stream stdout = Console.OpenStandardOutput();
                Thread.Sleep(clampedMs);
                GC.KeepAlive(stdout);
                return 0;
            }

            default:
            {
                Console.Error.WriteLine($"Unknown ChildProbe mode: {args[0]}");
                return 2;
            }
        }
    }
}
