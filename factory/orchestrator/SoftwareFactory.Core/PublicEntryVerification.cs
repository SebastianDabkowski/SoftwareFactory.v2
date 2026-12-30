namespace SoftwareFactory.Core;

/// <summary>Checks the mounted entry in a real browser before confirming public readiness.</summary>
public static class PublicEntryVerification
{
    public static async Task VerifyAsync(FactoryStore store, string project, string environment, FactoryOptions options, LocalDeployment plan, CancellationToken ct)
    {
        var configured = string.IsNullOrWhiteSpace(options.PublicAppOrigin) ? Environment.GetEnvironmentVariable("FACTORY_PUBLIC_ORIGIN") : options.PublicAppOrigin;
        if (string.IsNullOrWhiteSpace(configured)) return; // Local-only factory has no public entry to verify.
        var dev = QaPublicAddress.Create(configured, null, project);
        var url = new Uri(dev, FrontendMount.PathFor(project, environment));
        var backend = plan.Services.FirstOrDefault(s => s.Name.Equals("backend", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("api", StringComparison.OrdinalIgnoreCase));
        if (backend is not null)
        {
            var health = DeploymentValidator.HealthUri(backend.HealthUrl);
            if (health.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                var api = new Uri(dev, FrontendMount.PathFor(project, environment).TrimEnd('/') + health.PathAndQuery);
                using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
                using var response = await http.GetAsync(api, ct);
                if (!response.IsSuccessStatusCode) throw new IOException($"Public API health check {api} returned HTTP {(int)response.StatusCode}.");
                if (response.Content.Headers.ContentType?.MediaType?.Equals("text/html", StringComparison.OrdinalIgnoreCase) == true)
                    throw new IOException($"Public API health check {api} returned HTML instead of the API response.");
            }
        }
        var hostBrowser = environment is "stage" or "production" ? Environment.GetEnvironmentVariable("FACTORY_RELEASE_BROWSER_ROOT") : null;
        var projectRoot = hostBrowser ?? store.ProjectPath(project);
        var playwright = FactoryStore.SafePath(projectRoot, hostBrowser is null
            ? "tests/browser/node_modules/playwright/index.mjs" : "node_modules/playwright/index.mjs");
        if (!File.Exists(playwright)) throw new IOException("Public entry verification requires Playwright in tests/browser; install project browser dependencies before launch.");
        var command = new CommandSpec(options.NodeExecutable, ["--input-type=module", "--eval", Script, playwright, url.ToString()], TimeoutSeconds: 45, RequireCleanExit: true);
        var result = await new ProcessCommandRunner().RunAsync(command, projectRoot, ct);
        if (result.ExitCode != 0) throw new IOException("Public browser verification failed: " + (result.Output.Length > 3000 ? result.Output[^3000..] : result.Output));
    }
    private const string Script = """
        import {pathToFileURL} from 'node:url';
        const {chromium}=await import(pathToFileURL(process.argv[1]).href);
        const url=process.argv[2];
        let browser;
        try {
          browser=await chromium.launch({headless:true});
          const page=await browser.newPage();
          const failures=[];
          page.on('pageerror',error=>failures.push('JavaScript: '+error.message));
          page.on('response',response=>{if(response.request().resourceType()==='script' && response.status()>=400) failures.push('Script HTTP '+response.status()+': '+response.url());});
          const response=await page.goto(url,{waitUntil:'domcontentloaded',timeout:20000});
          if(!response?.ok()) throw Error('Entry HTTP '+(response?.status()??'no response'));
          try { await page.waitForFunction(()=>{const root=document.querySelector('#root'); return root ? root.children.length>0 : !!document.body?.innerText?.trim();},null,{timeout:15000}); }
          catch(error) { if(failures.length)throw Error(failures.join('; ')); throw error; }
          await page.waitForTimeout(1000);
          if(failures.length)throw Error(failures.join('; '));
          console.log('Public entry loaded in Chromium: '+url);
        } finally { await browser?.close(); }
        """;
}
