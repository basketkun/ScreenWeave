# 反馈与贡献

## 反馈问题

优先使用问题模板。请注明提供键鼠的一端、接收端、系统和软件版本，并写出能够重复观察到问题的最短步骤。可用“电脑 A、电脑 B、平板 C”描述布局。不要公开真实设备名、用户名、地址或配对资料。[安全问题请私下报告](SECURITY.md)。

## 本地验证

修改首次使用、授权、输入恢复或助手入口时，对照[交互设计与验收](docs/交互设计.md)检查默认路径、主动关闭和故障恢复。将复现用例放在能最早发现问题的测试层，并在变更说明中分开记录模拟环境与真机结果。

在仓库根目录运行以下检查。各平台构建要求见[构建指南](docs/BUILD.md)。

```sh
cargo fmt --all -- --check
cargo test --locked
cargo clippy --locked --all-targets -- -D warnings
python3 tests/agent_mcp.py --selectors
python3 scripts/check-public.py
python3 tests/package_preview.py
```

跨设备测试使用隔离的测试身份和样本文件。Android UI 测试只在专用模拟器上运行。请勿使用日常剪贴板或真实密码作为测试数据。

提交变更时说明原来的问题、修改内容和验证范围。涉及输入路由的修复，应同时检查正常进入、断线释放和紧急暂停。涉及平台权限时，说明哪些行为仍需在真实设备确认。
