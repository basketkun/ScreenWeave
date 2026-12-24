"""Record per-process PSS and CPU time on an isolated emulator with the app running."""
import re, time, statistics
from android_tablet import shell, verify_emulator
verify_emulator()
assert '屏间' in shell('dumpsys accessibility | grep "Bound services"')
pid=int(shell('pidof local.screenweave'))
ticks=int(shell('getconf CLK_TCK'))
shell('input keyevent 3')
print('Dedicated Android emulator, app in background, accessibility enabled, 1 paired Mac test peer',flush=True)
def sample():
    uptime=float(shell('cat /proc/uptime').split()[0])
    stat=shell(f'cat /proc/{pid}/stat').split()
    cpu=(int(stat[13])+int(stat[14]))/ticks
    memory=shell(f'dumpsys meminfo {pid}')
    pss=int(re.search('TOTAL PSS: +([0-9]+)',memory).group(1))/1024
    return uptime,cpu,pss
for n in range(3):
    time.sleep(120)
    start,c0,_=sample()
    data=[]
    for _ in range(60):
        time.sleep(10)
        end,c1,m=sample()
        data.append(m)
    elapsed=end-start
    print(f'trial={n+1} seconds={elapsed:.2f} core_pct={100*(c1-c0)/elapsed:.4f} pss_mean_mib={statistics.mean(data):.3f} peak_mib={max(data):.3f}',flush=True)
print('PASS',flush=True)
