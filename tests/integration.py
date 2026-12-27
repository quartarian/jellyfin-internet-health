"""End-to-end check in a disposable Jellyfin: python tests/integration.py IMAGE PLUGIN_DIR [SCREENSHOT_DIR]

Needs web access (it runs one real speed test) and Playwright with Chromium.
A second container stands in for the internet, because GitHub's runners block outgoing pings.
Stopping it, then cutting the network, proves that both kinds of outage are told apart and recorded.
"""
import json, secrets, subprocess, sys, time, traceback
from pathlib import Path
from playwright.sync_api import sync_playwright

image, package = sys.argv[1], Path(sys.argv[2]).resolve()
shots = Path(sys.argv[3]) if len(sys.argv) > 3 else None
NET, ID = 'jih-' + secrets.token_hex(4), '5b0f2c0e-6d0b-4d0e-9a55-3f6e7c1d8a42'

def run(*args):
    return subprocess.check_output(['docker', *args], text=True, stderr=subprocess.PIPE).strip()

token = ''
def api(route, payload=None, method=None, code=False):
    auth = 'MediaBrowser Client="Test", Device="Test", DeviceId="t", Version="1"' + (f', Token="{token}"' if token else '')
    args = ['curl', '-s', '-m', '10', '-H', 'Authorization: ' + auth]
    args += ['-o', '/dev/null', '-w', '%{http_code}'] if code else ['-f']
    if payload is not None: args += ['-H', 'Content-Type: application/json', '-d', json.dumps(payload)]
    if method: args += ['-X', method]
    text = run('exec', box, *args, 'http://127.0.0.1:8096/' + route)
    return text if code or not text or text[0] not in '{[' else json.loads(text)

def wait(what, test, seconds=60):
    end = time.time() + seconds
    while time.time() < end:
        try:
            value = test()
            if value: return value
        except subprocess.CalledProcessError: pass
        time.sleep(1)
    try: state = api('InternetHealth/Status')
    except subprocess.CalledProcessError: state = 'unavailable'
    pings = run('exec', box, 'cat', '/proc/sys/net/ipv4/ping_group_range')
    raise AssertionError(f'Timed out: {what}; status {state}; ping groups {pings}')

assert '${' not in (Path(__file__).parents[1] / 'dashboard.html').read_text(), 'Jellyfin Web would rewrite this'
run('pull', '-q', image)
# A fixed subnet is what lets the stand-in return with the same address.
prefix = f'10.{200 + secrets.randbelow(50)}.{secrets.randbelow(256)}'
gateway = prefix + '.1'  # Older Docker versions do not report a gateway they chose themselves.
run('network', 'create', '--subnet', prefix + '.0/24', '--gateway', gateway, NET)
peer = run('run', '-d', '--network', NET, '--entrypoint', '/bin/sleep', image, 'infinity')
address = run('inspect', peer, '-f', '{{(index .NetworkSettings.Networks "' + NET + '").IPAddress}}')
# In place before startup, so the default targets are never pinged: GitHub blocks them and they would count as loss.
settings = f'<?xml version="1.0"?><HealthConfig><Router>{gateway}</Router><Targets>{address}</Targets></HealthConfig>'
box = run('run', '-d', '-e', 'SETTINGS=' + settings, '--user', '1000:1000', '--network', NET, '-p', '127.0.0.1::8096', '-v', f'{package}:/package:ro',
          '--tmpfs', '/cache:mode=777', '--tmpfs', '/config:mode=777', '--entrypoint', '/bin/sh', image, '-c',
          'mkdir -p /config/plugins/InternetHealth /config/plugins/configurations && '
          'printf %s "$SETTINGS" > /config/plugins/configurations/Jellyfin.Plugin.InternetHealth.xml && '
          'cp /package/Jellyfin.Plugin.InternetHealth.dll /config/plugins/InternetHealth/ && exec /jellyfin/jellyfin')
try:
    wait('startup', lambda: api('Startup/Configuration', code=True) == '200', 90)
    password = secrets.token_urlsafe(12)
    api('Startup/Configuration', dict(UICulture='en-US', MetadataCountryCode='US', PreferredMetadataLanguage='en'))
    api('Startup/User'); api('Startup/User', dict(Name='tester', Password=password)); api('Startup/Complete', {})
    for route in ('Status', 'History'):
        assert api('InternetHealth/' + route, code=True) in ('401', '403')
    assert api('InternetHealth/SpeedTest', method='POST', code=True) in ('401', '403')
    token = api('Users/AuthenticateByName', dict(Username='tester', Pw=password))['AccessToken']

    status = wait('all legs', lambda: (s := api('InternetHealth/Status')) and len(s['legs']) == 2 and all(x.get('ms') for x in s['legs']) and s)
    print('online:', status['state'], [(x['role'], round(x['ms'], 1)) for x in status['legs']])
    assert status['state'] == 'ok' and not status.get('error')
    assert wait('public address', lambda: api('InternetHealth/Status').get('address'))

    assert api('InternetHealth/SpeedTest', method='POST', code=True) == '202'
    speed = wait('speed test', lambda: api('InternetHealth/History')['speeds'], 90)[0]
    print('speed:', speed)
    if '429' in (speed['error'] or ''):
        # Cloudflare often refuses the addresses GitHub's runners share. The refusal itself must be recorded properly.
        assert speed['down'] is None and speed['up'] is None, speed
        print('::notice title=Speed test::Cloudflare refused this runner (429), so speed was not measured in this run.')
    else:
        assert speed['error'] is None and speed['down'] > 1 and speed['up'] > 1, speed

    time.sleep(12)
    loss = api('InternetHealth/History')['loss']
    assert loss == 0, f'The speed test was recorded as {loss}% packet loss'

    def outage(kind, cut, restore):
        run(*cut)
        began = time.time()
        wait(kind + ' outage', lambda: api('InternetHealth/Status')['state'] == kind)
        print(f'{kind} outage noticed after {time.time() - began:.0f}s')
        time.sleep(5)
        run(*restore)
        wait('recovery', lambda: api('InternetHealth/Status')['state'] == 'ok')

    outage('internet', ('network', 'disconnect', NET, peer), ('network', 'connect', '--ip', address, NET, peer))
    outage('router', ('network', 'disconnect', NET, box), ('network', 'connect', NET, box))
    history = api('InternetHealth/History')
    print('outages:', history['outages'], 'uptime:', history['uptime'], 'down:', history['down'])
    assert [o['kind'] for o in history['outages']] == ['router', 'internet'] and all(o['end'] for o in history['outages'])
    assert 20 <= history['down'] <= 100

    port = run('port', box, '8096/tcp').splitlines()[0].split(':')[-1]
    base = f'http://127.0.0.1:{port}/web/index.html'
    with sync_playwright() as p:
        browser = p.chromium.launch()
        for name, width in (('phone', 390), ('desktop', 1280)):
            page = browser.new_page(viewport=dict(width=width, height=844))
            errors = []
            page.on('pageerror', lambda e: errors.append(str(e)))
            page.on('console', lambda m: errors.append(m.text) if m.type == 'error' and 'InternetHealth' in m.text else None)
            page.goto(base)
            page.locator('#txtManualName:visible, #loginPage .btnManual:visible').first.wait_for()
            for _ in range(15):
                if page.locator('#txtManualName').is_visible(): break
                try: page.locator('#loginPage .btnManual').click(timeout=1000)
                except Exception: pass
            page.locator('#txtManualName').fill('tester')
            page.locator('#txtManualPassword').fill(password)
            page.locator('#txtManualPassword').press('Enter')
            page.wait_for_url('**#/home*')
            user = page.evaluate('ApiClient.getCurrentUserId()')
            for theme in ('dark', 'light'):
                page.evaluate('a => ["-appTheme", "-dashboardTheme"].forEach(k => localStorage.setItem(a[0] + k, a[1]))', [user, theme])
                page.goto(base + '#/configurationpage?name=InternetHealth')
                page.reload()
                try: page.locator('.ih [data-ih=summary] article').first.wait_for(timeout=15000)
                except Exception:
                    print('PAGE', page.url, page.locator('body').inner_text()[:600], errors)
                    raise
                page.get_by_text('Home network down').wait_for()
                assert page.locator('.ih [data-ih=now] strong').inner_text() == 'Connected'
                assert page.locator('#ihRouter').input_value() == gateway
                assert page.evaluate('document.documentElement.scrollWidth <= innerWidth')
                if shots:
                    shots.mkdir(parents=True, exist_ok=True)
                    page.screenshot(path=str(shots / f'{name}-{theme}.png'), full_page=True)
            page.locator('#ihModem').fill('not an address')
            page.locator('.ih button[type=submit]').click()
            page.get_by_text('is not an IPv4 address').wait_for()
            page.locator('#ihModem').fill(gateway)
            page.locator('.ih button[type=submit]').click()
            page.get_by_text('Saved.').wait_for()
            assert api(f'Plugins/{ID}/Configuration')['Modem'] == gateway
            page.locator('.ih [data-ih=hours]').select_option('720')
            page.wait_for_timeout(1500)
            assert not errors, errors
            page.close()
        browser.close()
    assert 'Internet Health check failed' not in subprocess.run(['docker', 'logs', box], text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT).stdout
    print('passed')
except Exception as error:
    print(subprocess.run(['docker', 'logs', '--tail', '30', box], text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT).stdout)
    # Shown on the run's summary page, without needing the full log.
    print('::error title=Integration::' + f'{traceback.format_exc(limit=1)} {getattr(error, "stderr", None) or ""}'.replace('\n', '%0A')[:1500])
    raise
finally:
    run('rm', '-f', box, peer); run('network', 'rm', NET)
