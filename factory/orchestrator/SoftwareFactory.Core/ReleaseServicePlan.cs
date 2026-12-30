using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SoftwareFactory.Core;

/// <summary>Bind the saved commands on private ports and adapt their mount, without modifying the saved plan.</summary>
internal static class ReleaseServicePlan
{
    // Reviewers need evidence for the declared bindings. Only relocate a probe when a
    // separate, published environment is already using one of those ports.
    internal static LocalDeployment ForProbe(FactoryStore store, string project, LocalDeployment stage, string root)
    {
        var ports = stage.Services.Select(s => DeploymentValidator.HealthUri(s.HealthUrl).Port).ToHashSet();
        foreach (var target in new[] { FactoryEnvironment.Stage, FactoryEnvironment.Production })
        {
            var saved = new StageRuntimeStateStore(store, target).Read(project);
            if (saved?.Runtime.Status is RuntimeStatus.Running or RuntimeStatus.Starting
                && saved.Services.Any(s => ports.Contains(DeploymentValidator.HealthUri(s.HealthUrl).Port))
                && RuntimeControl.SupervisorAlive(saved.Runtime))
                return Bind(stage, project, FactoryEnvironment.Stage, probe: true, sourceRoot: root);
        }
        return stage;
    }

    internal static LocalDeployment Bind(LocalDeployment saved, string project, FactoryEnvironment target,
        string? publicOrigin = null, bool probe = false, string? sourceRoot = null)
    {
        var prod = target == FactoryEnvironment.Production;
        var from = FrontendMount.PathFor(project, "stage");
        var to = FrontendMount.PathFor(project, target.Key());
        var reserved = new List<TcpListener>();
        var ports = new Dictionary<int, int>();
        var original = saved.Services.Select(s => DeploymentValidator.HealthUri(s.HealthUrl).Port).ToHashSet();
        try
        {
            foreach (var service in saved.Services)
            {
                var uri = DeploymentValidator.HealthUri(service.HealthUrl);
                var number = uri.Port.ToString(CultureInfo.InvariantCulture);
                var args = service.Command.Arguments;
                var standard = args.Where((arg, i) => IsBinding(args, i, number, uri.Port)).Any();
                // Custom stage servers with positional ports can retain their declared binding.
                // A concurrent verification or production server needs a separate port.
                var positional = (prod || probe) && args.Contains(number);
                var configurableVite = sourceRoot is not null && ProductionFrontend.ViteDirectory(service, sourceRoot) is not null;
                if (!standard && !positional && !configurableVite && !(prod && ViteLaunch.Matches(service.Command)))
                {
                    if (prod) throw new InvalidDataException($"Prod: {service.Name} requires an explicit --port or --urls binding.");
                    continue;
                }
                int port;
                do
                {
                    var listener = new TcpListener(uri.HostNameType == UriHostNameType.IPv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
                    reserved.Add(listener);
                    listener.Start();
                    port = ((IPEndPoint)listener.LocalEndpoint).Port;
                } while (original.Contains(port) || ports.ContainsValue(port));
                ports.Add(uri.Port, port);
            }

            string Rewrite(string value, string? option = null)
            {
                if (prod && option?.Equals("--environment", StringComparison.OrdinalIgnoreCase) == true) return "Production";
                if (prod && option?.Equals("--App:PublicBaseUrl", StringComparison.OrdinalIgnoreCase) == true
                    && !string.IsNullOrWhiteSpace(publicOrigin))
                    return new Uri(QaPublicAddress.Create(publicOrigin, null, project), to).AbsoluteUri;
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && ports.TryGetValue(port, out var bound))
                    return bound.ToString(CultureInfo.InvariantCulture);
                if (prod && value.TrimEnd('/') == from.TrimEnd('/')) return value.EndsWith('/') ? to : to.TrimEnd('/');
                if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") || !address.IsLoopback)
                    return value;
                var builder = new UriBuilder(address);
                if (ports.TryGetValue(address.Port, out bound)) builder.Port = bound;
                if (prod && (builder.Path.StartsWith(from, StringComparison.Ordinal) || builder.Path == from.TrimEnd('/')))
                    builder.Path = to + builder.Path[Math.Min(from.Length, builder.Path.Length)..];
                return builder.Uri.AbsoluteUri;
            }

            CommandSpec Adjust(CommandSpec command)
            {
                var args = command.Arguments;
                var rewritten = new List<string>();
                for (var i = 0; i < args.Length; i++)
                {
                    var arg = args[i];
                    var eq = arg.StartsWith("--", StringComparison.Ordinal) ? arg.IndexOf('=') : -1;
                    var option = eq < 0 ? arg : arg[..eq];
                    if (prod && option is "--env-file" or "--env-file-if-exists")
                    {
                        if (!ViteLaunch.Matches(command)) throw new InvalidDataException("Prod cannot load a Stage environment file.");
                        if (eq < 0) i++;
                        continue;
                    }
                    rewritten.Add(eq < 0 ? Rewrite(arg, i > 0 ? args[i - 1] : null) : option + "=" + Rewrite(arg[(eq + 1)..], option));
                }
                return command with { Arguments = rewritten.ToArray() };
            }
            var plan = new LocalDeployment
            {
                IncrementOnly = saved.IncrementOnly, Verification = saved.Verification, LaunchVerification = saved.LaunchVerification,
                StagePreparation = saved.StagePreparation.Select(Adjust).ToList(),
                ProbeBootstrap = saved.ProbeBootstrap, Postgres = saved.Postgres,
                Services = saved.Services.Select(s => s with
                {
                    HealthUrl = Rewrite(s.HealthUrl), ProxyHealthUrl = s.ProxyHealthUrl is { } proxy ? Rewrite(proxy) : null,
                    Command = Adjust(s.Command)
                }).ToList()
            };
            DeploymentValidator.Validate(plan);
            return plan;
        }
        finally { foreach (var reservation in reserved) reservation.Stop(); }
    }

    private static bool IsBinding(string[] args, int i, string number, int port)
    {
        var value = args[i];
        var eq = value.StartsWith("--", StringComparison.Ordinal) ? value.IndexOf('=') : -1;
        var option = eq >= 0 ? value[..eq] : i > 0 ? args[i - 1] : "";
        if (eq >= 0) value = value[(eq + 1)..];
        if (option == "--port") return value == number;
        return option.Equals("--urls", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Port == port;
    }
}
