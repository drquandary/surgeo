import csv
import json
import math
import argparse
from pathlib import Path

parser=argparse.ArgumentParser()
parser.add_argument('--data',type=Path,required=True)
DATA=parser.parse_args().data

def distribution(values):
    a = sorted(values)
    if not a:
        return None
    return dict(n=len(a), mean=sum(a)/len(a), median=a[math.ceil(.5*len(a))-1],
                p95=a[math.ceil(.95*len(a))-1], p99=a[math.ceil(.99*len(a))-1], p999=a[math.ceil(.999*len(a))-1], max=a[-1])

def read(path):
    with path.open(newline='') as f:
        return [{k: v if k == 'step' else float(v) for k, v in r.items()} for r in csv.DictReader(f)]

result = {}
for path in sorted(DATA.glob('*.frames.csv')):
    tag = path.name.removesuffix('.frames.csv')
    rows = read(path)[1:-1]
    cut_rows = [r for r in rows if r['CutCalls'] or r['BladeResets'] or r['TopologyUploads'] or r['CompletedCuts'] or r['CutCommit_ms'] > .01 or r['SolverColoring_ms'] > .05]
    cut_ids={r['frame'] for r in cut_rows}
    ordinary = [r for r in rows if r['frame'] not in cut_ids]
    totals = {k: sum(r[k] for r in rows) for k in rows[0] if k.endswith('_ms') or k.endswith('Cuts') or k in ('CutCalls','BladeResets','TopologyUploads','FixedSteps','WorkerQueueOverflow','gc_count')}
    info = dict(frames=distribution([r['frame_ms'] for r in rows]), cut_frames=distribution([r['frame_ms'] for r in cut_rows]),
                ordinary_frames=distribution([r['frame_ms'] for r in ordinary]), totals=totals,
                phases={k: distribution([r[k] for r in rows]) for k in rows[0] if k.endswith('_ms')},
                gpu=distribution([r['gpu_frame_ms'] for r in read(DATA/(tag+'.gpu.csv')) if r['gpu_frame_ms'] > 0]),
                worst_frames=sorted(rows, key=lambda r: r['frame_ms'], reverse=True)[:10], workers={})
    for trace in sorted(DATA.glob(tag+'.*.worker.csv')):
        requests = read(trace)
        cuts = [r for r in requests if r['geometry']]
        info['workers'][trace.name] = dict(rows=len(requests), resets=sum(r['reset'] for r in requests),
            accepted_cuts=sum(r['cut'] for r in requests), geometry_updates=len(cuts),
            unfinished_visible=sum(r['visible_frame'] < 0 for r in cuts),
            max_queue_depth=max(r['queue_depth'] for r in requests),
            worker_execution=distribution([r['worker_cut_ms']+r['worker_surface_ms'] for r in cuts]),
            all_requests={k: distribution([r[k] for r in requests]) for k in ('queue_ms','snapshot_ms','worker_cut_ms','worker_surface_ms','commit_ms','commit_latency_ms')},
            changed_requests={k: distribution([r[k] for r in cuts]) for k in requests[0] if k in ('queue_ms','snapshot_ms','commit_ms','visible_latency_ms') or (k.startswith('worker_') and k.endswith('_ms'))},
            geometry_delay_frames=distribution([r['visible_frame']-r['enqueue_frame'] for r in cuts]),
            all_delay_frames=distribution([r['commit_frame']-r['enqueue_frame'] for r in requests]),
            worst_delays=sorted(cuts,key=lambda r:r['visible_latency_ms'],reverse=True)[:5])
    result[tag] = info
    print(tag, json.dumps({k: info[k] for k in ('frames','cut_frames','ordinary_frames','workers')}))
(DATA/'analysis.json').write_text(json.dumps(result,indent=2))
