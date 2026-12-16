import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from zipfile import ZipFile

DLL = Path(__file__).resolve().parents[1] / 'helper/bin/Release/net10.0/NugetBridge.dll'


class Workflow(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        base = Path(tmp.name)
        self.root = base / 'workspace with space'
        self.root.mkdir()
        self.env = dict(os.environ, HOME=str(base), DOTNET_CLI_HOME=str(base),
                        NUGET_PACKAGES=str(base / 'packages'), DOTNET_NOLOGO='1',
                        DOTNET_CLI_TELEMETRY_OPTOUT='1', NUGET_HTTP_CACHE_PATH=str(base / 'cache'))
        feed = base / 'feed'
        feed.mkdir()
        (self.root / 'NuGet.Config').write_text(f'<configuration><packageSources><clear/><add key="local" value="{feed}"/></packageSources></configuration>')
        for name, version in [('Demo.Base', '1.0.0'), ('Demo.Lib', '1.0.0'), ('Demo.Lib', '2.0.0'), ('Demo.Lib', '3.0.0-beta')]:
            deps = '<dependencies><dependency id="Demo.Base" version="1.0.0"/></dependencies>' if name == 'Demo.Lib' else ''
            with ZipFile(feed / f'{name}.{version}.nupkg', 'w') as z:
                z.writestr(f'{name}.nuspec', f'<package><metadata><id>{name}</id><version>{version}</version><authors>demo</authors><description>Test package</description>{deps}</metadata></package>')
                z.writestr('lib/net10.0/_._', '')
        self.project = self.root / 'A.csproj'
        self.project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>')
        (self.root / 'Demo.slnx').write_text('<Solution><Project Path="A.csproj"/></Solution>')

    def rpc(self, op, **params):
        msg = dict(root=str(self.root), op=op, seq=1, **params)
        out = subprocess.run(['dotnet', str(DLL)], input=json.dumps(msg), text=True, capture_output=True,
                             cwd=self.root, env=self.env, timeout=30, check=True)
        return json.loads(out.stdout)

    def test_package_cycle(self):
        self.assertIn('local', [s['name'] for s in self.rpc('sources')['sources']])
        self.assertEqual(self.rpc('scan')['members']['Demo.slnx'], ['A.csproj'])
        self.assertEqual(self.rpc('search', query='Demo.Lib', source='local')['packages'][0]['version'], '2.0.0')
        self.assertIn('3.0.0-beta', self.rpc('details', id='Demo.Lib', source='local', prerelease=True)['versions'])
        for action, version in [('add','1.0.0'), ('add','2.0.0'), ('add','1.0.0'), ('remove','')]:
            changes = [dict(action=action, version=version, id='Demo.Lib', source='local', project='A.csproj')]
            before = self.project.read_bytes()
            plan = self.rpc('preview', changes=changes)
            self.assertIn('token', plan, plan)
            self.assertEqual(before, self.project.read_bytes())
            self.assertIn('error', self.rpc('apply', changes=changes, token='wrong'))
            self.assertEqual(before, self.project.read_bytes())
            result = self.rpc('apply', changes=changes, token=plan['token'])
            self.assertIn('log', result, result)
            rows = self.rpc('scan')['projects'][0]['packages']
            if version == '1.0.0':
                batch = self.rpc('console', line='Update-Package Demo.* -Source local')
                self.assertEqual(batch['changes'][0]['version'], '2.0.0')
                self.assertIn('Demo.Lib', self.rpc('console', line='Get-Package -Updates -Source local')['log'])
            if action == 'remove':
                self.assertEqual(rows, [])
            else:
                self.assertTrue(any(r['id']=='Demo.Lib' and r['version']==version and not r['implicit'] for r in rows), rows)
                self.assertTrue(any(r['id']=='Demo.Base' and r['implicit'] for r in rows), rows)

    def test_search_page_size_and_prerelease(self):
        options = dict(settings={'pageSize': 1}, prerelease=True, query='Demo')
        first = self.rpc('search', **options)
        second = self.rpc('search', skip=1, **options)
        self.assertTrue(first['hasMore'])
        self.assertFalse(second['hasMore'])
        self.assertEqual({p['id']:p['version'] for p in first['packages'] + second['packages']},
                         {'Demo.Base':'1.0.0', 'Demo.Lib':'3.0.0-beta'})

    def test_package_information_and_installed_versions(self):
        package = Path(self.env['NUGET_PACKAGES']) / 'demo.lib'
        for version in ['1.10.0', '1.2.0', '2.0.0']:
            folder = package / version
            folder.mkdir(parents=True)
            (folder / 'demo.lib.nuspec').touch()
            if version != '2.0.0':
                (folder / '.nupkg.metadata').touch()
        detail = self.rpc('details', id='Demo.Lib')
        self.assertEqual(detail['installed'], [str(package / v) for v in ['1.2.0', '1.10.0']])
        self.assertEqual(detail['dependencies'][0]['packages'], [{'id': 'Demo.Base', 'range': '≥ 1.0.0'}])
        self.assertEqual(detail['authors'], 'demo')

    def test_local_symbol_index_and_forced_restore(self):
        runtimes = subprocess.check_output(['dotnet', '--list-runtimes'], text=True).splitlines()
        runtime = next(s for s in runtimes if s.startswith('Microsoft.NETCore.App 10.'))
        dll = Path(runtime.split('[')[1].rstrip(']')) / runtime.split()[1] / 'System.Text.Json.dll'
        with ZipFile(self.root.parent / 'feed/Demo.Base.1.0.0.nupkg', 'a') as archive:
            archive.write(dll, 'lib/net10.0/System.Text.Json.dll')
        self.project.write_text(self.project.read_text().replace('</Project>', '<ItemGroup><PackageReference Include="Demo.Base" Version="1.0.0"/></ItemGroup></Project>'))
        result = self.rpc('restore', scope='Demo.slnx', force=True)
        self.assertIn('log', result, result)
        for query in ['T:JsonSerializer', 'N:System.Text.Json']:
            hits = self.rpc('search', query=query, source='local')
            self.assertEqual([p['id'].lower() for p in hits['packages']], ['demo.base'], hits)
        folders = self.rpc('folders')['folders']
        self.assertTrue(any(f['name'] == 'global-packages' and f['bytes'] > 0 for f in folders))
        self.assertIn('folders', self.rpc('clear', names=['global-packages']))
        self.assertEqual(self.rpc('search', query='T:JsonSerializer', source='local')['packages'], [])

    def test_shared_version_and_stale_confirmation(self):
        props = self.root / 'Directory.Packages.props'
        props.write_text('<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="Demo.Lib" Version="1.0.0"/></ItemGroup></Project>')
        for name in ['A', 'B']:
            folder = self.root / name
            folder.mkdir()
            (folder / f'{name}.csproj').write_text(self.project.read_text().replace('</Project>', '<ItemGroup><PackageReference Include="Demo.Lib"/></ItemGroup></Project>'))
        self.project.unlink()
        changes = [dict(action='add', id='Demo.Lib', project='A/A.csproj', version='2.0.0', source='local')]
        plan = self.rpc('preview', changes=changes)
        self.assertIn('B/B.csproj', plan.get('summary', ''), plan)
        props.write_text(props.read_text() + '\n<!-- changed after preview -->')
        original = props.read_bytes()
        self.assertIn('error', self.rpc('apply', changes=changes, token=plan['token']))
        self.assertEqual(props.read_bytes(), original)
        plan = self.rpc('preview', changes=changes)
        result = self.rpc('apply', changes=changes, token=plan['token'])
        self.assertIn('log', result, result)
        self.assertIn('2.0.0', props.read_text())
        self.assertIn('changed after preview', props.read_text())

    def test_source_mapping_and_config_secrets(self):
        config = self.root / 'NuGet.Config'
        config.write_text(config.read_text().replace('</packageSources>', '<add key="private" value="https://example.invalid/nuget?token=should-not-appear"/></packageSources>').replace('</configuration>', '<packageSourceMapping><packageSource key="local"><package pattern="Demo.Base"/></packageSource></packageSourceMapping></configuration>'))
        self.assertNotIn('should-not-appear', json.dumps(self.rpc('sources')))
        result = self.rpc('search', source='local', query='Demo.Lib')
        self.assertEqual(result['packages'], [])
        self.assertIn('error', self.rpc('preview', changes=[dict(project='A.csproj', id='Demo.Lib', version='1.0.0', action='add', source='local')]))

    def test_source_warning_keeps_partial_results_without_disclosing_url(self):
        config = self.root / 'NuGet.Config'
        config.write_text(config.read_text().replace('</packageSources>',
            '<add key="blocked" value="http://example.invalid/nuget?token=secret"/></packageSources>'))
        for op, args in [('search', dict(query='Demo.Lib')), ('updates', dict(ids=['Demo.Lib']))]:
            result = self.rpc(op, **args)
            self.assertEqual(result['packages'][0]['version'], '2.0.0')
            self.assertIn('blocked：', result['warnings'][0])
            self.assertIn('HTTPS', result['warnings'][0])
            self.assertNotIn('secret', json.dumps(result))

    def test_flat_feed_continues_after_bad_package(self):
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
        from threading import Thread

        class FlatFeed(BaseHTTPRequestHandler):
            def do_GET(self):
                if self.path == '/index.json':
                    value = {'version': '3.0.0', 'resources': [
                        {'@id': f'http://127.0.0.1:{self.server.server_port}/flat/', '@type': 'PackageBaseAddress/3.0.0'}]}
                elif self.path == '/flat/broken/index.json':
                    self.send_error(403)
                    return
                else:
                    value = {'versions': ['1.0.0', '2.0.0-beta']}
                body = json.dumps(value).encode()
                self.send_response(200)
                self.send_header('Content-Type', 'application/json')
                self.send_header('Content-Length', str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, *args):
                pass

        with ThreadingHTTPServer(('127.0.0.1', 0), FlatFeed) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                config = self.root / 'NuGet.Config'
                config.write_text(config.read_text().replace('</packageSources>',
                    f'<add key="flat" value="http://127.0.0.1:{server.server_port}/index.json" allowInsecureConnections="true"/></packageSources>'))
                ids = ['Broken'] + [f'Example.{i}' for i in range(193)]
                result = self.rpc('updates', source='flat', ids=ids)
                self.assertEqual({p['id']: p['version'] for p in result['packages']},
                                 dict.fromkeys(ids[1:], '1.0.0'))
                self.assertIn('Broken', ' '.join(result['warnings']))
                preview = self.rpc('updates', source='flat', ids=['Example.192'], prerelease=True)
                self.assertEqual(preview['packages'][0]['version'], '2.0.0-beta')
            finally:
                server.shutdown()
                thread.join()

    def test_unavailable_service_index_keeps_local_updates(self):
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
        from threading import Thread

        class Unavailable(BaseHTTPRequestHandler):
            def do_GET(self):
                self.send_error(403)

            def log_message(self, *args):
                pass

        with ThreadingHTTPServer(('127.0.0.1', 0), Unavailable) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                config = self.root / 'NuGet.Config'
                config.write_text(config.read_text().replace('</packageSources>',
                    f'<add key="denied" value="http://127.0.0.1:{server.server_port}/index.json" allowInsecureConnections="true"/></packageSources>'))
                result = self.rpc('updates', ids=['Example.Unlisted' + str(i) for i in range(12)] + ['Demo.Lib'])
                self.assertEqual(result['packages'][0]['version'], '2.0.0')
                self.assertEqual(len(result['warnings']), 1, result)
                self.assertIn('denied：', result['warnings'][0])
                self.assertEqual(result['unavailable'], ['denied'])
                self.assertNotIn('源不支持此查询', result['warnings'][0])
                self.assertNotIn('127.0.0.1', result['warnings'][0])
            finally:
                server.shutdown()
                thread.join()

    def test_checkbox_filter_is_ephemeral_and_preserves_source_order(self):
        config = self.root / 'NuGet.Config'
        for name in ['mirror', 'offline']:
            source = self.root.parent / name
            source.mkdir()
            for package in (self.root.parent / 'feed').glob('*.nupkg'):
                (source / package.name).write_bytes(package.read_bytes())
            saved = self.rpc('sourceEdit', action='add', name=name, config=str(config), url=str(source), insecure=False, enabled=True)
            self.assertIn('sources', saved, saved)
        before = config.read_bytes()
        selected = ['offline', 'local']
        for op, params in [('search', dict(query='Demo.Lib')), ('updates', dict(ids=['Demo.Lib']))]:
            result = self.rpc(op, sourceNames=selected, **params)
            self.assertEqual(result['packages'][0]['sources'], ['local', 'offline'], result)
        self.assertEqual(self.rpc('details', id='Demo.Lib', sourceNames=['mirror'])['source'], 'mirror')
        self.assertIn('error', self.rpc('details', id='Demo.Lib', sourceNames=['offline'], source='local'))
        self.assertEqual(config.read_bytes(), before)

    def test_read_only_folder_guard(self):
        result = self.rpc('folders', quick=True)
        self.assertIn('folders', result, result)
        readonly = [f['name'] for f in result['folders'] if not f['clearable']]
        self.assertIn('local-packages', readonly)
        self.assertTrue(all(f['bytes'] is None for f in result['folders']))
        for name in readonly:
            self.assertIn('error', self.rpc('clear', names=[name]))

    def test_config_round_trip(self):
        config = str(self.root / 'NuGet.Config')
        path = str(self.root.parent / 'feed')
        for action in ['add', 'disable', 'enable', 'remove']:
            result = self.rpc('sourceEdit', action=action, name='second', config=config, url=path)
            self.assertIn('sources', result, result)
            row = next((s for s in result['sources'] if s['name'] == 'second'), None)
            if action == 'remove':
                self.assertIsNone(row)
            else:
                self.assertEqual(row['enabled'], action != 'disable')
        self.assertIn('error', self.rpc('sourceEdit', action='add', name='bad', config=str(self.project), url=path))

    def test_missing_package_does_not_leave_a_reference(self):
        changes = [dict(action='add', project='A.csproj', id='Demo.Missing', version='9.0.0', source='')]
        original = self.project.read_bytes()
        plan = self.rpc('preview', changes=changes)
        self.assertIn('token', plan, plan)
        self.assertIn('error', self.rpc('apply', changes=changes, token=plan['token']))
        self.assertEqual(self.project.read_bytes(), original)

    def test_legacy_config_is_not_active_after_sdk_migration(self):
        (self.root / 'packages.config').write_text('<packages><package id="Legacy" version="1.0.0"/></packages>')
        self.assertEqual(self.rpc('scan')['projects'][0]['packages'], [])
        self.project.write_text('<Project ToolsVersion="15.0"/>')
        self.assertEqual(self.rpc('scan')['projects'][0]['packages'][0]['id'], 'Legacy')
        self.assertIn('error', self.rpc('preview', changes=[dict(project='A.csproj', id='Legacy', action='remove')]))

    def test_console_and_guards(self):
        cmd = 'Install-Package Demo.Lib -Version 1.0.0 -ProjectName A -Source local'
        plan = self.rpc('console', line=cmd)
        self.assertEqual(plan['changes'][0]['project'], 'A.csproj')
        self.assertNotIn('PackageReference', self.project.read_text())
        self.assertIn('error', self.rpc('console', line='Install-Package Demo; whoami'))
        self.assertIn('error', self.rpc('preview', changes=[dict(action='add', version='1.0.0', id='Demo.Lib', project='../external.csproj')]))
        self.assertIn('error', self.rpc('clear', names=['../cache']))
        self.assertIn('error', self.rpc('openConfig', config=str(self.project)))


if __name__ == '__main__':
    unittest.main()
