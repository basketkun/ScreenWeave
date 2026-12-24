"""Run the opt-in isolated eight-hour fixture and record its process RSS on macOS."""
import csv, os, pathlib, re, subprocess, time
root = pathlib.Path(__file__).resolve().parents[1]
os.chdir(root)
log = root/'.build'
log.mkdir(exist_ok=True)
tag=os.environ.get('SW_SOAK_NAME','longevity')
if not re.fullmatch('[a-zA-Z0-9_-]{1,48}',tag):raise ValueError('invalid experiment name')
report=log/(tag+'.log')
with report.open('w') as f, (log/(tag+'-samples.csv')).open('w') as data:
    proc = subprocess.Popen(['cargo','test','--release','--locked','--test','mesh','loopback_longevity','--','--ignored','--nocapture'],
                            stdout=f,stderr=subprocess.STDOUT)
    writer = csv.writer(data)
    writer.writerow(['elapsed_s','rss_kib','cpu_pct'])
    start = time.monotonic()
    pid = None
    while proc.poll() is None:
        if pid is None:
            match = re.search(r'process=(\d+) duration_s=',report.read_text())
            if match:
                pid = match.group(1)
        if pid:
            result = subprocess.run(['ps','-o','rss=,%cpu=','-p',pid],text=True,capture_output=True)
            parts = result.stdout.strip().split()
            if len(parts) == 2:
                writer.writerow([round(time.monotonic()-start,2),*parts])
                data.flush()
        try:
            proc.wait(timeout=30 if pid else 1)
        except subprocess.TimeoutExpired:
            pass
    print('\n'.join(report.read_text().splitlines()[-6:]))
    raise SystemExit(proc.returncode)
