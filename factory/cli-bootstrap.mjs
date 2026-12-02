// Resolve/build an immutable factory CLI bundle. Does NOT run models or the CLI.
// The .cmd/.sh launcher invokes dotnet only AFTER this Node process has exited.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import {fileURLToPath} from 'node:url';
import {spawn} from 'node:child_process';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const cache = path.join(repo, '.artifacts', 'factory-cli');
const project = path.join(repo, 'factory', 'orchestrator', 'SoftwareFactory.Cli', 'SoftwareFactory.Cli.csproj');
function fingerprint() {
const hash = crypto.createHash('sha256');
function add(file) {
  hash.update(path.relative(repo, file).replaceAll('\\', '/'));
  hash.update('\0'); hash.update(fs.readFileSync(file)); hash.update('\0');
}
function walk(dir) {
  for (const entry of fs.readdirSync(dir, {withFileTypes:true}).sort((a,b)=>a.name.localeCompare(b.name, 'en'))) {
    if (['bin','obj','.git','.artifacts'].includes(entry.name)) continue;
    const full = path.join(dir, entry.name);
    if (entry.isSymbolicLink()) throw Error(`Factory source symlink not supported: ${full}`);
    if (entry.isDirectory()) walk(full);
    else if (entry.isFile()) add(full);
  }
}
for (const name of ['Directory.Build.props','Directory.Build.targets','Directory.Packages.props','global.json','NuGet.Config','nuget.config','.editorconfig','factory/cli-bootstrap.mjs']) {
  const file=path.join(repo,name); if(fs.existsSync(file))add(file);
}
walk(path.join(repo,'factory','orchestrator','SoftwareFactory.Core'));
walk(path.join(repo,'factory','orchestrator','SoftwareFactory.Cli'));
walk(path.join(repo,'factory','agents'));
return hash.digest('hex');
}
const version=fingerprint();
const target=path.join(cache,version);
const cli=path.join(target,'SoftwareFactory.Cli.dll');
function ready() {
  return ['complete.json','SoftwareFactory.Cli.dll','SoftwareFactory.Core.dll','SoftwareFactory.Cli.runtimeconfig.json','SoftwareFactory.Cli.deps.json']
    .every(name=>fs.existsSync(path.join(target,name)));
}
const sleep=ms=>new Promise(resolve=>setTimeout(resolve,ms));
let locked=false, staging;
const lock=path.join(cache,'build.lock');
try {
  fs.mkdirSync(cache,{recursive:true});
  const until=Date.now()+180000;
  while(!ready()) {
    if(fs.existsSync(target))throw Error(`Incomplete immutable CLI cache: ${target}. Stop factory processes and inspect/remove only this cache version.`);
    try {
      fs.writeFileSync(lock,JSON.stringify({pid:process.pid}),{flag:'wx'});
      locked=true;
      break;
    } catch(error) {
      if(error.code!=='EEXIST')throw error;
      // Remove only a demonstrably dead builder's lock; never kill a process or age out a live build.
      try {
        const owner=JSON.parse(fs.readFileSync(lock,'utf8'));
        if(Number.isInteger(owner.pid)&&owner.pid>0) {
          try {process.kill(owner.pid,0);} catch(e) {if(e.code==='ESRCH')fs.rmSync(lock,{force:true});}
        }
      } catch { /* a concurrent owner may still be writing the lock */ }
      if(Date.now()>until)throw Error(`Factory build is busy. Inspect ${lock}; no running process was stopped.`);
      await sleep(150);
    }
  }
  if(!ready()) {
    staging=fs.mkdtempSync(path.join(cache,'.build-'));
    process.stderr.write('Factory: preparing isolated CLI build (existing applications are not stopped).\n');
    const result=await new Promise((resolve,reject)=>{
      const child=spawn('dotnet',['build',project,'--configuration','Release','--artifacts-path',staging,'--nologo','--verbosity','minimal','--disable-build-servers'],
        {cwd:repo,stdio:['ignore','pipe','pipe'],windowsHide:true});
      child.stdout.on('data',data=>process.stderr.write(data));
      child.stderr.on('data',data=>process.stderr.write(data));
      child.once('error',reject);child.once('exit',code=>resolve(code));
    });
    if(result!==0)throw Error(`Isolated factory build failed (exit ${result}); no stale CLI will be executed.`);
    if(fingerprint()!==version)throw Error('Factory sources changed during compilation. Retry the command; no mixed-version bundle was published.');
    const built=path.join(staging,'bin','SoftwareFactory.Cli','release');
    const bundle=path.join(staging,'bundle');
    fs.cpSync(built,bundle,{recursive:true,errorOnExist:true});
    fs.writeFileSync(path.join(bundle,'complete.json'),JSON.stringify({sourceHash:version,builtAt:new Date().toISOString()}));
    fs.renameSync(bundle,target); // publish once, never rebuild into a folder used by a running process
  }
  process.stdout.write(cli+'\n');
} catch(error) {
  process.stderr.write(`ERROR: ${error.message}\n`);
  process.exitCode=1;
} finally {
  if(staging)fs.rmSync(staging,{recursive:true,force:true});
  if(locked)fs.rmSync(lock,{force:true});
}
