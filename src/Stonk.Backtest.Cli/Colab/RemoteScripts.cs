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
