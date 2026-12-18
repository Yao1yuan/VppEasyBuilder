"""Build-from-scratch cases: a real Copilot model builds a VisionPro application from an empty
ToolBlock through the driver's direct-edit MCP tools; the result is then run on the whole image
database and scored against what the images show. Every build uses quota.

  python build_case.py <case> --cli <copilot.exe> --driver <VppDriver.exe> [--kb <visionpro_all.db>]
  python build_case.py <case> --evaluate <workspace>      # score an earlier build, no model call

Python 3.8+, standard library only. Windows PowerShell runs the VisionPro helpers.
"""
import argparse, json, os, queue, shutil, subprocess, sys, tempfile, threading, time

HERE = os.path.dirname(os.path.abspath(__file__))
VPRO_ROOT = os.environ.get('VPRO_ROOT', r'C:\Program Files\Cognex\VisionPro')
TOOLS = ['vpp_load_file', 'vpp_list_tools', 'vpp_snapshot', 'vpp_inspect', 'vpp_get_property', 'vpp_set_property',
         'vpp_extract_script', 'vpp_inject_script', 'vpp_create_script', 'vpp_add_tool', 'vpp_add_terminal', 'vpp_add_binding',
         'vpp_add_item', 'vpp_run_tool', 'vpp_run_series', 'vpp_remove_tool', 'vpp_remove_binding', 'vpp_invoke_method',
         'kb_search', 'kb_members', 'kb_resolve', 'kb_open']


def powershell(script, *args):
    cmd = ['powershell', '-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', os.path.join(HERE, script)] + list(args)
    return subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace', check=True).stdout


def evaluate(case, workspace, out):
    """Runs the built Task on every image and compares with 'expected' and with the original sample."""
    text = powershell('evaluate.ps1', '-Vpp', os.path.join(workspace, 'task.vpp'),
                      '-Idb', os.path.join(VPRO_ROOT, 'Images', case['idb']), '-Outputs', ','.join(case['outputs']))
    rows, structure = [], {}
    for line in text.splitlines():
        if line.startswith('TOOLS '): structure = json.loads(line[6:])
        elif line.startswith('RESULT '): rows.append(json.loads(line[7:]))
    out(f"structure: tools {structure.get('tools')}, script {structure.get('script')}")
    tolerance = case.get('tolerance', {})

    def same(name, got, want):
        if got is None or want is None: return False
        if name in tolerance: return abs(got - want) <= tolerance[name] * abs(want)
        return got == want

    score = {'images': len(rows), 'correct': 0, 'sample_correct': 0}
    first = case['outputs'][0]
    for row in rows:
        i, values = row['image'], row['values']
        ok = all(same(n, values.get(n), case['expected'][n][i]) for n in case['expected'])
        sample_ok = all(same(n, case['sample_outputs'][n][i], case['expected'][n][i]) for n in case['expected'])
        score['correct'] += ok; score['sample_correct'] += sample_ok
        out(f"  image {i}: {row['result']:7} {json.dumps(values)}  expected {first}={case['expected'][first][i]}"
            f"  sample {case['sample_outputs'][first][i]}  {'OK' if ok else 'WRONG'}")
    out(f"score: {score['correct']}/{score['images']} correct (original sample: {score['sample_correct']}/{score['images']})")
    score['structure'] = structure
    return score


def build(name, case, args, out):
    ws = os.path.join(args.workdir, f"{name}-{time.strftime('%Y%m%d-%H%M%S')}")
    os.makedirs(os.path.join(ws, '.github', 'agents'))
    vpp = os.path.join(ws, 'task.vpp')
    idb = os.path.join(VPRO_ROOT, 'Images', case['idb'])
    out(powershell('make_start.ps1', '-Idb', idb, '-Out', vpp, '-Png', os.path.join(ws, 'images')).strip())

    skill = os.path.join(os.path.dirname(args.driver), 'visionpro-expert.md')
    rules = open(skill, encoding='utf-8').read()
    rules = rules.split('---', 2)[2] if rules.startswith('---') else rules
    tools = ['view', 'glob', 'grep'] + ['vpro-expert/' + t for t in TOOLS]
    profile = ('---\nname: vpp-builder\ntools: ' + json.dumps(tools) + '\nstrict-tools-list: true\ndeferred-tool-loading: false\n'
               'include-custom-instructions: false\ndescription: Build and verify Cognex VisionPro ToolBlocks through the VisionPro MCP driver.\n---\n\n'
               'Direct-edit build mode on a disposable working copy. The engineer has approved in advance every edit to the loaded '
               'project, pattern training, script creation and injection, and running "Task", its tools and vpp_run_series with '
               'confirm_external=true. No camera or I/O is attached. Do not ask questions; make reasonable engineering choices and '
               'state them. Default reply language: English.\n' + rules)
    open(os.path.join(ws, '.github', 'agents', 'vpp-builder.agent.md'), 'w', encoding='utf-8').write(profile)
    env_kb = {'VPRO_KB_DB': args.kb} if args.kb else {}
    json.dump({'mcpServers': {'vpro-expert': {'type': 'local', 'tools': TOOLS, 'command': args.driver, 'args': [vpp],
                                              'env': env_kb, 'timeout': 180000}}}, open(os.path.join(ws, 'mcp.json'), 'w'))

    cli = [args.cli, '--acp', '--disable-builtin-mcps', '--no-ask-user', '--sync-session=off', '--agent', 'vpp-builder',
           '--additional-mcp-config', '@' + os.path.join(ws, 'mcp.json'), '--allow-tool'] + [f'vpro-expert({t})' for t in TOOLS] + \
          ['view', 'glob', 'grep', '--deny-tool', 'shell', 'write']
    if args.model: cli += ['--model', args.model]
    p = subprocess.Popen(cli, cwd=ws, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=dict(os.environ, **env_kb))
    inbox, log = queue.Queue(), open(os.path.join(ws, 'acp.jsonl'), 'w', encoding='utf-8')

    def reader():
        for raw in p.stdout:
            line = raw.decode('utf-8', 'replace').strip()
            if line:
                log.write(line + '\n'); log.flush()
                try: inbox.put(json.loads(line))
                except ValueError: pass
        inbox.put(None)
    threading.Thread(target=reader, daemon=True).start()

    def send(o): p.stdin.write((json.dumps(o) + '\n').encode()); p.stdin.flush()
    stats = {'calls': [], 'failed': 0, 'models': []}
    text, rid = {}, [0]

    def request(method, params, timeout=3600):
        rid[0] += 1; me = rid[0]
        send({'jsonrpc': '2.0', 'id': me, 'method': method, 'params': params})
        end = time.time() + timeout
        while time.time() < end:
            try: m = inbox.get(timeout=1)
            except queue.Empty: continue
            if m is None: raise RuntimeError('Copilot CLI exited')
            if m.get('id') == me and 'method' not in m:
                if 'error' in m: raise RuntimeError(m['error'])
                return m['result']
            meth = m.get('method')
            if meth == 'session/update':
                u = m['params']['update']; k = u.get('sessionUpdate')
                if k == 'tool_call':
                    stats['calls'].append((u.get('title') or '').replace('vpro-expert-', ''))
                    out(f"  [{len(stats['calls']):3}] {stats['calls'][-1]} {json.dumps(u.get('rawInput'), ensure_ascii=False)[:200]}")
                elif k == 'tool_call_update' and u.get('status') == 'failed':
                    stats['failed'] += 1
                    out('        FAILED: ' + str((u.get('rawOutput') or {}).get('message', ''))[:240])
                elif k == 'agent_message_chunk':
                    mid = u.get('messageId', ''); text[mid] = text.get(mid, '') + u.get('content', {}).get('text', '')
            elif meth == 'github.com/copilot/sessionEvent' and m['params'].get('type') == 'assistant.usage':
                model = m['params']['data'].get('modelDisplayName') or m['params']['data'].get('model')
                if model and model not in stats['models']: stats['models'].append(model)
            elif meth == 'session/request_permission':
                options = m['params'].get('options', [])
                reject = next((o for o in options if o.get('kind') == 'reject_once'), None)
                send({'jsonrpc': '2.0', 'id': m['id'], 'result': {'outcome': {'outcome': 'selected', 'optionId': reject['optionId']} if reject else {'outcome': 'cancelled'}}})
            elif 'id' in m and meth:
                send({'jsonrpc': '2.0', 'id': m['id'], 'error': {'code': -32601, 'message': 'not supported'}})
        raise TimeoutError(method)

    t0 = time.time()
    request('initialize', {'protocolVersion': 1, 'clientCapabilities': {'_meta': {'github.com/copilot': {'interactive': False, 'events': ['assistant.usage']}}}})
    sid = request('session/new', {'cwd': ws, 'mcpServers': []})['sessionId']
    prompt = case['prompt'].replace('{vpp}', vpp).replace('{idb}', idb)
    stop = request('session/prompt', {'sessionId': sid, 'prompt': [{'type': 'text', 'text': prompt}]})['stopReason']
    stats['seconds'] = round(time.time() - t0)
    out(f"stop={stop}, {stats['seconds']} s, {len(stats['calls'])} calls, {stats['failed']} failed, models {stats['models']}")
    out('answer:\n' + '\n'.join(v.strip() for v in text.values() if v.strip()))
    p.stdin.close()
    try: p.wait(20)
    except subprocess.TimeoutExpired: p.kill()
    return ws, stats


def main():
    cases = json.load(open(os.path.join(HERE, 'cases.json'), encoding='utf-8'))
    parser = argparse.ArgumentParser()
    parser.add_argument('case', choices=[k for k in cases if not k.startswith('_')])
    parser.add_argument('--cli'); parser.add_argument('--driver'); parser.add_argument('--kb'); parser.add_argument('--model')
    parser.add_argument('--evaluate', metavar='WORKSPACE', help='score an existing build without calling a model')
    parser.add_argument('--workdir', default=os.path.join(tempfile.gettempdir(), 'VppBuildCases'))
    args = parser.parse_args()
    case = cases[args.case]
    lines = []
    def out(s):
        print(s); lines.append(s)
    if args.evaluate:
        ws, stats = os.path.abspath(args.evaluate), {}
    else:
        if not args.cli or not args.driver: parser.error('--cli and --driver are required to build')
        args.driver = os.path.abspath(args.driver)
        ws, stats = build(args.case, case, args, out)
    stats['score'] = evaluate(case, ws, out)
    open(os.path.join(ws, 'report.txt'), 'w', encoding='utf-8').write('\n'.join(lines) + '\n')
    json.dump(stats, open(os.path.join(ws, 'stats.json'), 'w'), indent=1)
    print('report:', os.path.join(ws, 'report.txt'))


if __name__ == '__main__':
    main()
