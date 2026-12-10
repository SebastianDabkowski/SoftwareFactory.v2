namespace SoftwareFactory.Core;

/// <summary>Host-owned finite probe of the exact service declarations, independent of generated wrappers.</summary>
public static class ServiceLaunchProbe
{
    public const string Marker = "FACTORY_DIRECT_SERVICES_PROBE";
    internal const string ResultPrefix = "SERVICE_PROBE_RESULT ";
    public const int StabilitySeconds = 90;

    public static CommandSpec Create(LocalDeployment plan, string root, TimeSpan? observationWindow = null, string? stageBasePath = null)
    {
        DeploymentValidator.Validate(plan);
        foreach (var service in plan.Services)
            _ = FactoryStore.SafePath(root, service.Command.WorkingDirectory);
        var seconds = (observationWindow ?? TimeSpan.FromSeconds(StabilitySeconds)).TotalSeconds;
        if (seconds is < 0 or > StabilitySeconds) throw new ArgumentOutOfRangeException(nameof(observationWindow));
        return new("node", ["--input-type=module", "--eval", Script, Json.Serialize(new
        {
            services = plan.Services.Select(service => new
            {
                service.Name, service.Command, service.StartupTimeoutSeconds, service.BrowserEntryPoint,
                healthUrl = FrontendMount.HealthUrl(service, stageBasePath),
                proxyHealthUrl = FrontendMount.ProxyHealthUrl(service, stageBasePath),
                environment = FrontendMount.StageEnvironment(service, plan.Services, stageBasePath)
            }),
            observationMs = (int)Math.Ceiling(seconds * 1000)
        })], TimeoutSeconds: plan.Services.Sum(s => s.StartupTimeoutSeconds) + (int)Math.Ceiling(seconds) + 45,
            RequireCleanExit: true);
    }

    internal static bool IsHostProbe(CommandSpec command) => command.Arguments is ["--input-type=module", "--eval", Script, _];

    // Passed as an argument, not a shell command or a project-editable acceptance harness.
    // ProcessCommandRunner additionally contains all descendants in a Windows job/Linux process group.
    private const string Script = """
        import {spawn} from 'node:child_process';
        import net from 'node:net';
        import http from 'node:http';
        import https from 'node:https';
        import path from 'node:path';
        const marker='FACTORY_DIRECT_SERVICES_PROBE';
        const {services,observationMs}=JSON.parse(process.argv[1]);
        const children=[];
        const checks=services.map(service=>[
          {url:service.healthUrl,type:service.browserEntryPoint?'html':null},
          ...((observationMs||service.browserEntryPoint)&&service.proxyHealthUrl
            ?[{url:service.proxyHealthUrl,type:service.browserEntryPoint?'api':null}]:[])
        ]);
        const targets=checks.flat();
        const samples=[];
        let readyAt=null,elapsedMs=0,failure=null;
        const cleanupErrors=[];
        const delay=ms=>new Promise(r=>setTimeout(r,ms));
        const fail=message=>{throw Error(message);};
        function vacant(url){
          return new Promise((resolve,reject)=>{
            const socket=net.connect({host:url.hostname.replace(/^\[|\]$/g,''),port:Number(url.port)||(url.protocol==='https:'?443:80)});
            socket.setTimeout(1000);
            socket.once('connect',()=>{socket.destroy();reject(Error(`Port already occupied: ${url}; existing owner was NOT stopped`));});
            socket.once('error',e=>{socket.destroy();e.code==='ECONNREFUSED'?resolve():reject(e);});
            socket.once('timeout',()=>{socket.destroy();reject(Error(`Port check timed out: ${url}`));});
          });
        }
        function probe(target){
          const url=new URL(target.url);
          return new Promise((resolve,reject)=>{
            // No environment proxy and no redirect following, matching LocalApplicationHost.
            const req=(url.protocol==='https:'?https:http).get(url,{agent:false},res=>{
              clearTimeout(timer);
              const contentType=(res.headers['content-type']||'').split(';',1)[0].trim().toLowerCase();
              const html=contentType==='text/html'||contentType==='application/xhtml+xml';
              const typeOk=target.type==='html'?html:target.type==='api'?!html:true;
              const status=`HTTP ${res.statusCode}`+(typeOk?'':` returned ${contentType||'no content type'}; expected ${target.type==='html'?'HTML':'a non-HTML API response'}`);
              const result={ok:res.statusCode>=200&&res.statusCode<300&&typeOk,code:res.statusCode,status};
              res.destroy();resolve(result);
            });
            const timer=setTimeout(()=>req.destroy(Error('HTTP probe timeout')),1500);
            req.once('error',e=>{clearTimeout(timer);reject(e);});
          });
        }
        const alive=item=>!!item.child.pid&&!item.error&&!item.exit;
        function assertAlive(phase){
          for(const item of children){
            if(item.error)fail(`${item.service.name}: ${item.error.message}`);
            if(!alive(item))fail(`${item.service.name} exited ${phase} (${item.exit?.code??item.exit?.signal}); cwd=${item.cwd}`);
          }
        }
        async function observe(){
          const start=performance.now();
          do {
            const responses=await Promise.all(targets.map(target=>probe(target).catch(e=>({ok:false,code:null,status:e.message}))));
            elapsedMs=Math.floor(performance.now()-start);
            samples.push([Date.now(),elapsedMs,children.map(alive),responses.map(r=>r.code??null)]);
            assertAlive('during observation');
            const failed=responses.findIndex(r=>!r.ok);
            if(failed>=0)fail(`${targets[failed].url} during observation: ${responses[failed].status}`);
            if(elapsedMs>=observationMs)break;
            await delay(Math.min(1000,observationMs-elapsedMs));
          } while(true);
        }
        async function stop(item){
          if(item.child.pid){
            if(alive(item))item.stopRequestedAt=new Date().toISOString();
            if(process.platform==='win32'&&item.stopRequestedAt){
              await new Promise((resolve,reject)=>{
                const killer=spawn('taskkill.exe',['/PID',String(item.child.pid),'/T','/F'],{stdio:'ignore',windowsHide:true});
                killer.once('error',reject);killer.once('exit',code=>code===0||item.exit?resolve():reject(Error(`taskkill failed: ${code}`)));
              });
            }else if(process.platform!=='win32'){
              try{process.kill(-item.child.pid,'SIGKILL');}catch(e){if(e.code!=='ESRCH')throw e;}
            }
          }
          let timer;
          try{await Promise.race([item.done,new Promise((_,reject)=>{timer=setTimeout(()=>reject(Error(`Cleanup timeout: ${item.service.name}`)),5000);})]);}
          finally{clearTimeout(timer);}
        }
        try{
          console.log(marker+': checking exact supervisor commands (not wrapper Ctrl+C conformance)');
          for(const service of services)await vacant(new URL(service.healthUrl));
          for(const service of services){
            const cwd=path.resolve(service.command.workingDirectory);
            console.log(JSON.stringify({name:service.name,command:service.command,cwd}));
            const child=spawn(service.command.fileName,service.command.arguments,{cwd,env:{...process.env,...service.environment},shell:false,windowsHide:true,detached:process.platform!=='win32',stdio:['ignore','pipe','pipe']});
            const item={service,child,cwd,exit:null,stopRequestedAt:null,stderrBytes:0,stderrTail:Buffer.alloc(0)};children.push(item);
            item.done=new Promise(resolve=>child.once('close',resolve));
            child.once('error',error=>{item.error=error;});
            child.once('exit',(code,signal)=>{item.exit={at:new Date().toISOString(),code,signal,beforeStop:!item.stopRequestedAt};});
            // Keep child logs off the host-only structured result channel (stdout).
            child.stdout.on('data',x=>process.stderr.write(`[${service.name} stdout] ${x}`));
            child.stderr.on('data',x=>{
              item.stderrBytes+=x.length;
              item.stderrTail=Buffer.concat([item.stderrTail,x.subarray(-192)]).subarray(-192);
              process.stderr.write(`[${service.name} stderr] ${x}`);
            });
          }
          async function waitForHealth(item, target, end){
            const url=new URL(target.url);
            let last='No HTTP response';
            while(performance.now()<end){
              assertAlive('before readiness');
              try{
                const result=await probe(target);last=result.status;
                if(result.ok){console.log(`READY [${item.service.name}]: ${url} (${last})`);return;}
              }catch(e){last=e.message;}
              await delay(100);
            }
            fail(`${item.service.name}: ${last} at ${url}; cwd=${item.cwd}. Check workingDirectory, entry point/root and health route; wrapper success does not verify service declarations.`);
          }
          for(const [index,item] of children.entries()){
            const end=performance.now()+item.service.startupTimeoutSeconds*1000;
            for(const target of checks[index])await waitForHealth(item,target,end);
          }
          assertAlive('before readiness');
          readyAt=new Date().toISOString();
          console.log(marker+': HTTP readiness confirmed for every service');
          if(observationMs)await observe();
          assertAlive('before probe teardown');
        }catch(e){failure=e.message;console.log(marker+': '+failure);}
        finally{
          const stopped=await Promise.allSettled(children.map(stop));
          for(const result of stopped)if(result.status==='rejected')cleanupErrors.push(result.reason.message);
          // This only checks ports originally established as vacant; never stop a foreign listener.
          for(const {service} of children){
            try{await vacant(new URL(service.healthUrl));}catch(e){cleanupErrors.push(e.message);}
          }
          const unexpected=children.find(item=>item.exit?.beforeStop);
          if(unexpected&&!failure)failure=`${unexpected.service.name} exited before probe teardown (${unexpected.exit.code??unexpected.exit.signal})`;
          if(failure||cleanupErrors.length)process.exitCode=1;
          console.log(marker+': finite probe finished'+(cleanupErrors.length?'; cleanup failed':'; owned services stopped'));
          console.log('SERVICE_PROBE_RESULT '+JSON.stringify({
            outcome:failure||cleanupErrors.length?'failed':observationMs?'no-early-exit-observed':'readiness-only',
            readyAt,observationMs,elapsedMs,failure,cleanupErrors,teardown:'forced (not wrapper Ctrl+C)',
            services:children.map(x=>({name:x.service.name,cwd:x.cwd,pid:x.child.pid??null,stopRequestedAt:x.stopRequestedAt,
              exit:x.exit,stderrBytes:x.stderrBytes,stderrTail:x.stderrTail.toString('utf8')})),
            targets:targets.map(target=>target.url),sampleColumns:['unixMs','elapsedMs','aliveByService','httpStatusByTarget'],samples
          }));
        }
        """;
}
