"""Test first launch on an isolated AOSP emulator. Does not grant permissions.

Start the fresh, unpaired app in the foreground with accessibility turned off.
Exercise the main action twice. Leave the emulator in the system settings.
"""
import time
from android_tablet import click, shell, tree


def run():
    if not __debug__ or shell('getprop ro.kernel.qemu') != '1':
        raise RuntimeError('Use a dedicated emulator with assertions enabled')
    foreground = "dumpsys activity activities | grep ResumedActivity | sed -n '1p'"
    def await_screen(package):
        for _ in range(14):
            top = shell(foreground)
            if package in top:
                return top
            time.sleep(.35)
        raise AssertionError(top)

    assert 'local.screenweave/' in shell(foreground)
    assert 'local.screenweave/' not in shell('settings get secure enabled_accessibility_services')
    action = '去开启无障碍'
    for attempt in range(2):
        nodes = tree()
        text = [n.get('text','') for n in nodes]
        assert action in text and '暂时只传文件' in text
        assert not any(s in text for s in ('完成','用电脑添加这台电视','开始连接'))
        if attempt:
            assert any('尚未开启' in t for t in text), 'Missing instructions after declining'
        if 'TV' in text:
            time.sleep(.5)
            shell('input keyevent 23')
        else:
            click(action,nodes)
        result = await_screen('com.android.settings/')
        assert 'accessibility' in result.lower(), result
        if not attempt:
            time.sleep(1.2)
            shell('input keyevent 4')
            await_screen('local.screenweave/')
            time.sleep(.9)
    print('PASS first-screen accessibility request, Settings, decline, retry')


if __name__ == '__main__':
    run()
