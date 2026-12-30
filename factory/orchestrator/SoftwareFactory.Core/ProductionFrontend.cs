namespace SoftwareFactory.Core;

/// <summary>Build a Vite entry for the public mount and serve only the output. The public router owns /api.</summary>
internal static class ProductionFrontend
{
    internal static string? ViteDirectory(LocalService service, string root)
    {
        var command = service.Command;
        if (ViteLaunch.Matches(command)) return command.WorkingDirectory;
        if (Path.GetFileNameWithoutExtension(command.FileName) != "node" || command.Arguments.Length == 0) return null;
        var path = command.Arguments[0].Replace('\\', '/');
        if (path.EndsWith("/" + ViteLaunch.Entry, StringComparison.Ordinal))
        {
            var relative = command.WorkingDirectory + "/" + path[..^(ViteLaunch.Entry.Length + 1)];
            _ = FactoryStore.SafePath(root, relative);
            return relative;
        }
        // A legacy static frontend can use a project script to start Vite on process.env.PORT.
        // Only recognize a verifiable Vite package and an explicit launcher, never an arbitrary Node server.
        if (!FrontendMount.IsFrontend(service) || !path.EndsWith(".mjs", StringComparison.Ordinal)) return null;
        var app = FactoryStore.SafePath(root, command.WorkingDirectory);
        var script = Path.GetFullPath(Path.Combine(app, path));
        if (!script.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        script = FactoryStore.SafePath(root, Path.GetRelativePath(root, script).Replace('\\', '/'));
        if (!File.Exists(script) || new FileInfo(script).Length > 256000 || !ViteLaunch.CanRestore(app)
            || !File.Exists(FactoryStore.SafePath(app, "index.html"))) return null;
        var content = File.ReadAllText(script);
        return content.Contains("process.env.PORT", StringComparison.Ordinal)
            && content.Contains("vite", StringComparison.OrdinalIgnoreCase)
            && File.ReadAllText(FactoryStore.SafePath(app, "package.json")).Contains("\"vite\"", StringComparison.Ordinal)
            ? command.WorkingDirectory : null;
    }

    internal static CommandSpec Build(string directory, string prefix) =>
        new("node", [ViteLaunch.Entry, "build", "--mode", "production", "--base", prefix, "--outDir", "dist"],
            directory, 300, true);

    internal static CommandSpec Serve(LocalService service, string directory, string prefix)
    {
        var address = DeploymentValidator.HealthUri(service.HealthUrl);
        return new("node", ["--input-type=module", "--eval", Script, "--", address.DnsSafeHost,
            address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), prefix], directory);
    }

    private const string Script = """
        import {createServer} from 'node:http';
        import {lstat,realpath} from 'node:fs/promises';
        import {createReadStream} from 'node:fs';
        import path from 'node:path';
        const [host,port,base]=process.argv.slice(1);
        const root=await realpath('dist');
        if ((await lstat('dist')).isSymbolicLink() || !(await lstat('dist/index.html')).isFile()) throw Error('Invalid production build');
        const types=new Map(Object.entries({
          '.html':'text/html; charset=utf-8','.css':'text/css','.js':'text/javascript','.mjs':'text/javascript',
          '.json':'application/json','.webmanifest':'application/manifest+json','.txt':'text/plain','.wasm':'application/wasm',
          '.png':'image/png','.jpg':'image/jpeg','.jpeg':'image/jpeg','.svg':'image/svg+xml','.ico':'image/x-icon',
          '.webp':'image/webp','.gif':'image/gif','.avif':'image/avif','.woff2':'font/woff2','.woff':'font/woff',
          '.ttf':'font/ttf','.mp4':'video/mp4','.pdf':'application/pdf','.xml':'application/xml'
        }));
        createServer(async (req,res)=>{
          const reject=code=>res.writeHead(code).end();
          try {
            if (!['GET','HEAD'].includes(req.method)) return reject(405);
            const pathname=decodeURIComponent(req.url.split('?')[0]);
            if (!pathname.startsWith(base)) return reject(404);
            let name=pathname.slice(base.length) || 'index.html';
            if (name.includes('\\') || name.includes(':') || name.split('/').some(s=>s.startsWith('.')) || /^api(\/|$)/i.test(name)) return reject(404);
            let file=path.resolve(root,name);
            let stat=await lstat(file).catch(()=>null);
            if ((!stat || stat.isDirectory()) && !path.extname(name) && req.headers.accept?.includes('text/html')) {
              file=path.join(root,'index.html'); stat=await lstat(file);
            }
            const mime=types.get(path.extname(file).toLowerCase());
            if (!mime || !stat?.isFile() || !file.startsWith(root+path.sep) || await realpath(file)!==file) return reject(404);
            res.writeHead(200,{'content-type':mime,'content-length':stat.size,'x-content-type-options':'nosniff','cache-control':'no-cache'});
            if (req.method==='HEAD') return res.end();
            createReadStream(file).on('error',()=>res.destroy()).pipe(res);
          } catch { if(!res.headersSent) reject(400); else res.destroy(); }
        }).listen(Number(port),host);
        """;
}
