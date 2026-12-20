using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>
/// The short Python snippets the driver sends with execute_code. Each one finishes in seconds (far under the 600 s
/// limit), may be repeated without harm, and prints one line <c>STONK_COLAB_JSON {…}</c> as its answer. The search
/// itself runs in the background (nohup, its own process group), never inside a call.
/// </summary>
public static class RemoteScripts
{
    public const string Repository = "seokhoyoun/stonk";

    private const string Common = """
        import json, os, time
        def done(o):
            print("STONK_COLAB_JSON " + json.dumps(o))
        def read(p):
            try:
                with open(p) as f:
                    return f.read().strip()
            except FileNotFoundError:
                return None
        def alive(pid):
            try:
                with open('/proc/%d/stat' % pid) as f:
                    s = f.read()
                return s[s.rfind(')') + 2] != 'Z'
            except (FileNotFoundError, ValueError):
                return False
        def job_state(run):
            job = read(run + '/job-id')
            pid = read(run + '/search.pid')
            ex = read(run + '/search.exit')
            if job is None:
                st = 'none'
            elif ex is not None and ex != '':
                st = 'exited'
            elif pid and alive(int(pid)):
                st = 'running'
            else:
                st = 'lost'
            return {'job': job, 'state': st, 'exit': int(ex) if ex not in (None, '') and ex.lstrip('-').isdigit() else None,
                    'pid': int(pid) if pid and pid.isdigit() else None}
        def sha256(p):
            import hashlib
            h = hashlib.sha256()
            with open(p, 'rb') as f:
                for b in iter(lambda: f.read(1 << 20), b''):
                    h.update(b)
            return h.hexdigest()
        def untar(path, dest):
            import tarfile
            with tarfile.open(path) as t:
                if hasattr(tarfile, 'data_filter'):
                    t.extractall(dest, filter='data')
                else:
                    t.extractall(dest)

        """;

    /// <summary>
    /// Puts the tagged linux-x64 release on the runtime (GitHub download, SHA-256 checked) unless it is there, and
    /// answers what the machine is: CPUs, memory, tool version.
    /// </summary>
    public static string Install(string version, RemoteLayout layout) => Script("install", new JsonObject
    {
        ["version"] = version,
        ["repo"] = Repository,
        ["toolDir"] = layout.ToolDir
    }, """
        import subprocess, urllib.request
        t0 = time.time()
        v = P['version']
        d = P['toolDir']
        os.makedirs(d, exist_ok=True)
        name = 'stonk-research-v' + v + '-linux-x64'
        exe = os.path.join(d, name, 'stonk-research')
        downloaded = False
        if not os.path.exists(exe):
            base = 'https://github.com/' + P['repo'] + '/releases/download/v' + v + '/'
            arc = os.path.join(d, name + '.tar.gz')
            urllib.request.urlretrieve(base + name + '.tar.gz', arc)
            urllib.request.urlretrieve(base + name + '.tar.gz.sha256', arc + '.sha256')
            want = read(arc + '.sha256').split()[0].lower()
            got = sha256(arc)
            if got != want:
                os.remove(arc)
                raise RuntimeError('SHA-256 of ' + name + '.tar.gz does not match its .sha256 file')
            untar(arc, d)
            os.remove(arc)
            downloaded = True
        icu = subprocess.run('ldconfig -p', shell=True, capture_output=True, text=True).stdout
        if 'libicuuc' not in icu:
            subprocess.run('apt-get update -qq && apt-get install -y -qq libicu-dev', shell=True, check=True, capture_output=True)
        env = dict(os.environ, STONK_RESEARCH_NO_UPDATE_CHECK='1')
        ver = subprocess.run([exe, '--version'], capture_output=True, text=True, env=env, timeout=120)
        mem = 0
        with open('/proc/meminfo') as f:
            for line in f:
                if line.startswith('MemTotal:'):
                    mem = int(line.split()[1]) * 1024
        done({'exe': exe, 'version': ver.stdout.strip(), 'versionExit': ver.returncode, 'downloaded': downloaded,
              'nproc': os.cpu_count(), 'affinity': len(os.sched_getaffinity(0)), 'memBytes': mem,
              'seconds': round(time.time() - t0, 1)})
        """);

    /// <summary>The state of the background search on this runtime, and which input pack it holds.</summary>
    public static string State(RemoteLayout layout) => Script("state", new JsonObject
    {
        ["runDir"] = layout.RunDir,
        ["inputDir"] = layout.InputDir,
        ["uploadDir"] = layout.UploadDir,
        ["outDir"] = layout.OutDir
    }, """
        os.makedirs(P['runDir'], exist_ok=True)
        os.makedirs(P['uploadDir'], exist_ok=True)
        os.makedirs(P['outDir'], exist_ok=True)
        s = job_state(P['runDir'])
        s['inputSha256'] = read(P['inputDir'] + '/.pack-sha256')
        s['hasCheckpoint'] = os.path.exists(os.path.join(P['outDir'], 'search-checkpoint.json'))
        done(s)
        """);

    /// <summary>Removes the named files from the runtime's output folder (another search's checkpoint and ledger).</summary>
    public static string ClearOut(IReadOnlyList<string> names, RemoteLayout layout) => Script("clear-out", new JsonObject
    {
        ["names"] = new JsonArray(names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
        ["outDir"] = layout.OutDir
    }, """
        removed = []
        for n in P['names']:
            try:
                os.remove(os.path.join(P['outDir'], n))
                removed.append(n)
            except FileNotFoundError:
                pass
        done({'removed': removed})
        """);

    /// <summary>Checks the uploaded pack's SHA-256 and unpacks it into the input folder.</summary>
    public static string Extract(string sha256, RemoteLayout layout) => Script("extract", new JsonObject
    {
        ["sha256"] = sha256,
        ["upload"] = layout.UploadFile,
        ["inputDir"] = layout.InputDir
    }, """
        import shutil
        t0 = time.time()
        got = sha256(P['upload'])
        if got != P['sha256']:
            done({'ok': False, 'sha256': got})
        else:
            shutil.rmtree(P['inputDir'], ignore_errors=True)
            os.makedirs(P['inputDir'])
            untar(P['upload'], P['inputDir'])
            with open(P['inputDir'] + '/.pack-sha256', 'w') as f:
                f.write(P['sha256'])
            os.remove(P['upload'])
            done({'ok': True, 'seconds': round(time.time() - t0, 1)})
        """);

    /// <summary>
    /// Fetches files from Drive with the Drive API (no <c>drive.mount()</c>: an API runtime has no consent window), eight
    /// at a time, into the cache folder under their content names; a file already there with the right size (and
    /// SHA-256, where given) is not fetched again. The token comes in a file that is read and removed before anything
    /// else, and it is never printed. Stops starting new fetches after <c>budget</c> seconds and answers how many
    /// remain, so one call stays far under the 600 s limit; the driver calls again with a fresh token.
    /// </summary>
    public static string DriveFetch(IReadOnlyList<DriveDownload> items, int budgetSeconds, RemoteLayout layout) => Script("drive-fetch", new JsonObject
    {
        ["items"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.Id,
            ["cache"] = i.CacheName,
            ["size"] = i.Size,
            ["sha256"] = i.Sha256,
            ["label"] = i.Label
        }).ToArray()),
        ["budget"] = budgetSeconds,
        ["cacheDir"] = layout.DriveCacheDir,
        ["tokenFile"] = layout.DriveTokenFile
    }, """
        import shutil, threading, urllib.error, urllib.parse, urllib.request
        from concurrent.futures import ThreadPoolExecutor
        t0 = time.time()
        try:
            with open(P['tokenFile']) as f:
                token = f.read().strip()
        finally:
            try:
                os.remove(P['tokenFile'])
            except FileNotFoundError:
                pass
        cache = P['cacheDir']
        os.makedirs(cache, exist_ok=True)
        deadline = t0 + P['budget']
        def have(it):
            p = os.path.join(cache, it['cache'])
            return os.path.exists(p) and os.path.getsize(p) == it['size'] and (not it['sha256'] or sha256(p) == it['sha256'])
        def get(it):
            if have(it):
                return (0, True)
            if time.time() > deadline:
                return (0, False)
            part = os.path.join(cache, '.part-' + it['cache'] + '-' + str(threading.get_ident()))
            url = 'https://www.googleapis.com/drive/v3/files/' + urllib.parse.quote(it['id'], safe='') + '?alt=media&supportsAllDrives=true'
            for attempt in range(7):
                req = urllib.request.Request(url, headers={'Authorization': 'Bearer ' + token})
                try:
                    with urllib.request.urlopen(req, timeout=240) as r, open(part, 'wb') as f:
                        shutil.copyfileobj(r, f, 1 << 20)
                    break
                except urllib.error.HTTPError as e:
                    body = b''
                    try:
                        body = e.read(2000)
                    except Exception:
                        pass
                    limited = e.code in (429, 500, 502, 503, 504) or (e.code == 403 and b'ateLimitExceeded' in body)
                    if limited and attempt < 6:
                        time.sleep(min(60, 2 ** attempt))
                        continue
                    raise RuntimeError('Drive HTTP %d for %s' % (e.code, it['label'])) from None
                except (urllib.error.URLError, OSError) as e:
                    if attempt < 6:
                        time.sleep(min(60, 2 ** attempt))
                        continue
                    raise RuntimeError('Drive connection failed for %s: %s' % (it['label'], type(e).__name__)) from None
            n = os.path.getsize(part)
            if n != it['size'] or (it['sha256'] and sha256(part) != it['sha256']):
                os.remove(part)
                raise RuntimeError('DRIVE_DIFFERS %s: the file on Drive is not the one the research PC has' % it['label'])
            os.replace(part, os.path.join(cache, it['cache']))
            return (n, True)
        with ThreadPoolExecutor(8) as ex:
            got = list(ex.map(get, P['items']))
        del token
        done({'bytes': sum(g[0] for g in got), 'fetched': sum(1 for g in got if g[0] > 0),
              'remaining': sum(1 for g in got if not g[1]), 'seconds': round(time.time() - t0, 1)})
        """);

    /// <summary>
    /// Builds the input folder from the fetched files: the listed day files out of the server's day archives, then the
    /// research PC's pieces, and checks the whole folder against the PC's list of every file with its size and SHA-256.
    /// Any file missing, extra or different: the folder is removed and the answer is not ok (the driver stops).
    /// </summary>
    public static string DriveAssemble(string inputSha256, string manifestCacheName, string manifestSha256, RemoteLayout layout) => Script("drive-assemble", new JsonObject
    {
        ["inputSha256"] = inputSha256,
        ["manifest"] = manifestCacheName,
        ["manifestSha256"] = manifestSha256,
        ["cacheDir"] = layout.DriveCacheDir,
        ["inputDir"] = layout.InputDir
    }, """
        import gzip, hashlib, shutil, tarfile
        t0 = time.time()
        cache = P['cacheDir']
        inp = P['inputDir']
        with gzip.open(os.path.join(cache, P['manifest']), 'rb') as f:
            raw = f.read()
        if hashlib.sha256(raw).hexdigest() != P['manifestSha256']:
            done({'ok': False, 'reason': 'manifest', 'examples': []})
        else:
            m = json.loads(raw)
            shutil.rmtree(inp, ignore_errors=True)
            os.makedirs(inp)
            for a in m['archives']:
                take = set(n for n in a['take'] if n == os.path.basename(n) and not n.startswith('.'))
                prefix = 'bars/' + a['date'] + '/'
                dest_dir = os.path.join(inp, 'data', a['date'])
                os.makedirs(dest_dir, exist_ok=True)
                with tarfile.open(os.path.join(cache, a['cache'])) as t:
                    for mem in t:
                        if mem.isfile() and mem.name.startswith(prefix) and mem.name[len(prefix):] in take:
                            with t.extractfile(mem) as src, open(os.path.join(dest_dir, mem.name[len(prefix):]), 'wb') as dst:
                                shutil.copyfileobj(src, dst, 1 << 20)
            for p in m['pieces']:
                untar(os.path.join(cache, p['cache']), inp)
            want = {f[0]: (f[1], f[2]) for f in m['files']}
            have = {}
            for root, dirs, files in os.walk(inp):
                for n in files:
                    full = os.path.join(root, n)
                    have[os.path.relpath(full, inp).replace(os.sep, '/')] = full
            missing = sorted(n for n in want if n not in have)
            extra = sorted(n for n in have if n not in want)
            different = sorted(n for n in want if n in have and (os.path.getsize(have[n]) != want[n][0] or sha256(have[n]) != want[n][1]))
            if missing or extra or different:
                shutil.rmtree(inp, ignore_errors=True)
                done({'ok': False, 'reason': 'files', 'missing': len(missing), 'extra': len(extra), 'different': len(different),
                      'examples': (different + missing + extra)[:5]})
            else:
                with open(inp + '/.pack-sha256', 'w') as f:
                    f.write(P['inputSha256'])
                done({'ok': True, 'files': len(want), 'bytes': sum(v[0] for v in want.values()), 'seconds': round(time.time() - t0, 1)})
        """);

    /// <summary>The SHA-256 of a file on the runtime (null when missing).</summary>
    public static string Hash(string path) => Script("hash", new JsonObject { ["path"] = path }, """
        done({'sha256': sha256(P['path']) if os.path.exists(P['path']) else None,
              'size': os.path.getsize(P['path']) if os.path.exists(P['path']) else None})
        """);

    /// <summary>
    /// Starts the search in the background (nohup, new session) unless this job already runs. Its output goes to
    /// <c>run/search.log</c> and its exit code to <c>run/search.exit</c> when it ends.
    /// </summary>
    public static string Start(string job, string exe, IReadOnlyList<string> args, RemoteLayout layout) => Script("start", new JsonObject
    {
        ["job"] = job,
        ["exe"] = exe,
        ["args"] = new JsonArray(args.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
        ["runDir"] = layout.RunDir,
        ["outDir"] = layout.OutDir
    }, """
        import shlex, subprocess
        run = P['runDir']
        os.makedirs(run, exist_ok=True)
        os.makedirs(P['outDir'], exist_ok=True)
        s = job_state(run)
        if s['state'] == 'running':
            s['started'] = False
            done(s)
        else:
            for n in ('search.pid', 'search.exit', 'search.exit.tmp', 'search.log'):
                try:
                    os.remove(os.path.join(run, n))
                except FileNotFoundError:
                    pass
            with open(run + '/job-id', 'w') as f:
                f.write(P['job'])
            q = shlex.quote
            cmd = ' '.join(q(a) for a in [P['exe']] + P['args'])
            script = (cmd + ' > ' + q(run + '/search.log') + ' 2>&1; echo $? > ' + q(run + '/search.exit.tmp') +
                      ' && mv ' + q(run + '/search.exit.tmp') + ' ' + q(run + '/search.exit'))
            env = dict(os.environ, STONK_RESEARCH_NO_UPDATE_CHECK='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
            p = subprocess.Popen(['nohup', 'bash', '-c', script], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                 stderr=subprocess.DEVNULL, start_new_session=True, cwd=P['outDir'], env=env)
            with open(run + '/search.pid', 'w') as f:
                f.write(str(p.pid))
            done({'job': P['job'], 'state': 'running', 'pid': p.pid, 'started': True})
        """);

    /// <summary>
    /// One look at the search: its state, the log lines after <paramref name="afterLine"/> (at most
    /// <paramref name="maxLines"/>, each cut to 400 characters), and the checkpoint's size and time.
    /// </summary>
    public static string Poll(int afterLine, int maxLines, RemoteLayout layout) => Script("poll", new JsonObject
    {
        ["after"] = afterLine,
        ["maxLines"] = maxLines,
        ["runDir"] = layout.RunDir,
        ["outDir"] = layout.OutDir
    }, """
        s = job_state(P['runDir'])
        lines = []
        count = 0
        first = P['after']
        try:
            with open(P['runDir'] + '/search.log', 'rb') as f:
                text = f.read().decode('utf-8', 'replace')
            all_lines = text.splitlines()
            count = len(all_lines)
            first = max(P['after'], count - P['maxLines'])
            lines = [l[:400] for l in all_lines[first:]]
        except FileNotFoundError:
            pass
        cp = os.path.join(P['outDir'], 'search-checkpoint.json')
        s['checkpoint'] = {'size': os.path.getsize(cp), 'mtime': os.path.getmtime(cp)} if os.path.exists(cp) else None
        s['lineCount'] = count
        s['firstLine'] = first
        s['lines'] = lines
        done(s)
        """);

    /// <summary>Asks the search to stop (SIGINT to its process group: it writes its checkpoint) and waits for it.</summary>
    public static string Stop(int waitSeconds, RemoteLayout layout) => Script("stop", new JsonObject
    {
        ["wait"] = waitSeconds,
        ["runDir"] = layout.RunDir
    }, """
        import signal
        s = job_state(P['runDir'])
        if s['state'] == 'running' and s['pid']:
            try:
                os.killpg(s['pid'], signal.SIGINT)
            except ProcessLookupError:
                pass
            end = time.time() + P['wait']
            while time.time() < end and job_state(P['runDir'])['state'] == 'running':
                time.sleep(1)
            s = job_state(P['runDir'])
        done(s)
        """);

    /// <summary>The size and SHA-256 of each named file in the output folder (and the log) that exists.</summary>
    public static string Files(IReadOnlyList<string> names, RemoteLayout layout) => Script("files", new JsonObject
    {
        ["names"] = new JsonArray(names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
        ["outDir"] = layout.OutDir,
        ["log"] = layout.LogFile
    }, """
        files = []
        for n in P['names']:
            p = os.path.join(P['outDir'], n)
            if os.path.exists(p):
                files.append({'name': n, 'path': p, 'size': os.path.getsize(p), 'sha256': sha256(p)})
        if os.path.exists(P['log']):
            files.append({'name': 'colab-search.log', 'path': P['log'], 'size': os.path.getsize(P['log']), 'sha256': sha256(P['log'])})
        done({'files': files})
        """);

    /// <summary>
    /// A snippet: the step line, the shared helpers, the parameters as JSON (a JSON string is a valid Python string
    /// literal, so nothing from the command line is ever spliced into code), then the body.
    /// </summary>
    private static string Script(string step, JsonObject parameters, string body)
    {
        var literal = JsonSerializer.Serialize(parameters.ToJsonString());
        return $"# stonk-colab:{step}\n{Common}P = json.loads({literal})\n{body}";
    }
}
