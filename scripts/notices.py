"""Collect package attribution from the locked build without storing developer paths."""
import json, re, subprocess, sys
from pathlib import Path
root=Path(__file__).resolve().parents[1]
meta=json.loads(subprocess.check_output(['cargo','metadata','--locked','--format-version=1'],cwd=root))
deps=Path(sys.argv[1]).read_text()
names=set()
for group,artifact,version,selected in re.findall(r'([\w.-]+):([\w.-]+):([0-9][\w.-]*)(?: -> ([0-9][\w.-]*))?',deps):
    names.add(group+':'+artifact+':'+(selected or version))
assert names
doc=['# 第三方组件与授权','',
     'Rust 依赖取自 Cargo.lock 的完整解析结果，包括构建、测试及其他目标使用的包。Android 列表来自 releaseRuntimeClasspath。Windows x64 发行包内置 Microsoft .NET 10 桌面运行时，运行时许可和第三方声明见包内的 DOTNET-NOTICES.txt。',
     '','## Rust','','| 包 | 版本 | 清单声明 |','| --- | --- | --- |']
localsend='https://github.com/localsend/localsend/tree/c9c3e3fc01fbf96a835838b067a30f51787344bc/packages/core/src'
doc[4:4]=['## LocalSend','',f'屏间采用 [LocalSend 的 Rust 文件传输代码]({localsend})，遵循 Apache-2.0。原样保留跨平台文件名规则，复用文件描述和时间信息结构，将分块读写适配到已打开的文件和现有配对连接。Android 的目录查询与文件描述符读写改编自 [LocalSend Android](https://github.com/localsend/localsend/tree/c9c3e3fc01fbf96a835838b067a30f51787344bc/app/android/app/src/main/kotlin/org/localsend/localsend_app)。修改说明在源码的 `core/src/transfer/localsend/mod.rs`、`FastDocumentFile.kt` 和 `DocumentBatch.kt`，许可全文随安装包和源码提供。','']
texts={(root/'core/src/transfer/localsend/LICENSE').read_text().strip():['LocalSend contributors / Apache-2.0 / c9c3e3fc01fbf96a835838b067a30f51787344bc']}
missing=[]
for pkg in sorted(meta['packages'],key=lambda p:(p['name'],p['version'])):
    if not pkg['source']:continue
    name,ver=pkg['name'],pkg['version']
    doc.append(f"| [{name}](https://crates.io/crates/{name}/{ver}) | {ver} | {pkg['license']} |")
    folder=Path(pkg['manifest_path']).parent
    files=[f for f in folder.iterdir() if f.is_file()and f.name.upper().startswith(('LICENSE','LICENCE','COPYING','NOTICE','COPYRIGHT','UNLICENSE'))]
    if not files:missing.append((name,ver,pkg.get('repository')))
    for path in sorted(files):
        body=path.read_text(errors='replace').strip()
        if body:texts.setdefault(body,[]).append(f"{name} {ver} / {path.name}")
if missing:
    doc+=['','以下依赖的发布源码根目录没有单独的许可文件。上表列出了包清单中的许可声明，可在各自的项目仓库查阅上游说明。','']
    for name,ver,repo in missing:
        if not repo or not repo.startswith('https://'):
            raise ValueError('Review upstream notice for '+name)
        doc.append(f'- [{name} {ver}]({repo})')
if any(x.startswith('dev.rikka.shizuku:') for x in names):
    # Same MIT license text. Preserve the Shizuku API upstream attribution.
    template=next(text for text in texts if text.startswith('MIT License') and 'Brian Warner' in text)
    texts['MIT License\n\nCopyright (c) 2021 RikkaW\n\n'+template[template.index('Permission is hereby granted'):]]=['Shizuku API 13.1.5 / LICENSE']
doc+=['','## Android 与构建工具' ,'',
      '本次使用 AndroidX、Kotlin、kotlinx、JetBrains annotations、Guava listenablefuture、JSpecify 和 Shizuku API。依赖清单如下。具体以各发行包和上游授权文件为准。',
      '','[Shizuku API](https://github.com/RikkaApps/Shizuku-API/blob/master/LICENSE) · [AndroidX 项目](https://android.googlesource.com/platform/frameworks/support/+/androidx-main/LICENSE.txt) · [Kotlin](https://github.com/JetBrains/kotlin/blob/master/license/LICENSE.txt) · [Gradle Wrapper](https://github.com/gradle/gradle/blob/master/LICENSE) · [JSpecify](https://github.com/jspecify/jspecify/blob/main/LICENSE) · [Guava](https://github.com/google/guava/blob/master/LICENSE)','','~~~',*sorted(names),'~~~','',
      '## 可选的 MCP 客户端接入','',
      '本地适配器直接使用 [MCP Python SDK](https://pypi.org/project/mcp/)、[AnyIO](https://pypi.org/project/anyio/) 和 [filelock](https://pypi.org/project/filelock/)。发行文件包含适配器与[依赖锁文件](../agent/screenweave_mcp.py.lock)。首次接入时由 uv 按锁文件安装 Python 依赖，发行包未附这些库的副本。','',
      '## 授权文件','','收集到的第三方许可文本保存在同目录的 THIRD-PARTY-LICENSES.txt。相同文本合并列出。']
(root/'docs/NOTICES.md').write_text('\n'.join(doc)+'\n')
with (root/'docs/THIRD-PARTY-LICENSES.txt').open('w') as f:
    for body,who in texts.items():
        f.write('\n'+'='*74+'\n'+'\n'.join(who)+'\n'+'='*74+'\n'+body+'\n')
print(len(meta['packages'])-1,'Cargo packages,',len(names),'Android modules;',len(texts),'distinct notices; no license file at root:',missing)
