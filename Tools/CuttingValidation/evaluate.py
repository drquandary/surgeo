"""Evaluate immutable replay evidence. Decisions never edit or promote source code."""
import argparse
import csv
import json
import math
import re
import statistics
import struct
from pathlib import Path
from PIL import Image

def read_rows(path):
    with path.open(newline='') as stream:
        return [{k:v if k=='step' else float(v) for k,v in row.items()} for row in csv.DictReader(stream)]

def percentile(values,fraction=.95):
    values=sorted(values)
    return values[math.ceil(fraction*len(values))-1]

def invariant_errors(folder,policy):
    folder=Path(folder); errors=[]
    for tag in policy['tags']:
        try:
            log=(folder/(tag+'.log')).read_text(encoding='utf-8-sig')
            summaries=[line for line in log.splitlines() if 'organ cutting lab summary:' in line]
            if len(summaries)!=1: raise ValueError('expected exactly one complete lab summary')
            summary=summaries[0]
            if f"; cuts {policy['expected_cuts']}," not in summary: errors.append(tag+': successful cut count differs')
            for organ,pieces in policy['expected_pieces'].items():
                part=summary.split(organ+':',1)[1].split(';',1)[0]
                if f'pieces {pieces}, inverted 0, model valid' not in part: errors.append(tag+': '+organ+' geometry failed')
            if f"opening {policy['expected_opening_mm']:.1f} mm" not in log: errors.append(tag+': wound opening differs')
            if 'background cutting halted' in log or 'queue is full' in log: errors.append(tag+': worker failure or queue overflow')
            if re.search(r'(^|\n)(?:\w*Exception:|.*error CS\d+)',log): errors.append(tag+': player exception or compile error')
            image=(folder/(tag+'.png')).read_bytes()
            if image[:8]!=b'\x89PNG\r\n\x1a\n' or len(image)<1024: errors.append(tag+': incomplete screenshot')
            elif struct.unpack('>II',image[16:24])!=(policy['expected_width'],policy['expected_height']): errors.append(tag+': screenshot resolution differs')
            with Image.open(folder/(tag+'.png')) as picture:
                low,high=picture.convert('L').getextrema()
                if high-low<5: errors.append(tag+': blank or nearly uniform rendered capture')
            if tag=='worker-control': continue
            meta=(folder/(tag+'.meta.txt')).read_text()
            expected=(f"GPU {policy['expected_gpu']}",f"API {policy['expected_api']}",
                      f"Screen {policy['expected_width']}x{policy['expected_height']}",'VSync 0','Frame timing feature True','Capture overflow False')
            for text in expected:
                if text not in meta: errors.append(tag+': metadata does not match '+text)
            frames=read_rows(folder/(tag+'.frames.csv'))
            if len(frames)<100: errors.append(tag+': insufficient captured frames')
            if any(not math.isfinite(r['frame_ms']) or r['frame_ms']<=0 for r in frames): errors.append(tag+': invalid frame timing')
            if sum(r['WorkerQueueOverflow'] for r in frames)!=0: errors.append(tag+': frame queue-overflow counter is nonzero')
            gpu=read_rows(folder/(tag+'.gpu.csv'))
            if any(not math.isfinite(r['gpu_frame_ms']) for r in gpu): errors.append(tag+': nonfinite GPU timing')
            if sum(r['gpu_frame_ms']>0 for r in gpu)<30: errors.append(tag+': insufficient valid GPU samples')
            if tag.startswith('worker-'):
                traces=list(folder.glob(tag+'.*.worker.csv'))
                if len(traces)!=2: errors.append(tag+': missing organ traces')
                accepted=0; completed=0
                for trace in traces:
                    rows=read_rows(trace)
                    ids=[r['request'] for r in rows]
                    if ids!=list(range(1,len(rows)+1)): errors.append(trace.name+': unordered or missing request IDs')
                    accepted+=sum(r['cut'] for r in rows); completed+=sum(1-r['reset'] for r in rows)
                    trace_meta=Path(str(trace)+'.meta.txt').read_text()
                    if 'trace_overflow=False' not in trace_meta or 'worker_failed=False' not in trace_meta: errors.append(trace.name+': fault or incomplete trace')
                    if not re.search(r'^queue_max=\d+$',trace_meta,re.MULTILINE): errors.append(trace.name+': missing queue maximum')
                    for row in rows:
                        values=[v for k,v in row.items() if k.endswith('_ms')]
                        if any(not math.isfinite(v) or v<0 for v in values): errors.append(trace.name+': invalid request timing'); break
                        if not row['enqueue_frame']<=row['dispatch_frame']<=row['commit_frame']<=row['visible_frame']:
                            errors.append(trace.name+': invalid or unfinished publication order'); break
                if accepted!=policy['expected_cuts']: errors.append(tag+': committed cut count differs')
                if completed!=sum(r['CompletedCuts'] for r in frames): errors.append(tag+': completion counters disagree')
        except (OSError,ValueError,KeyError,IndexError,struct.error) as error:
            errors.append(tag+': incomplete evidence: '+str(error))
    return errors

def metrics(folder):
    folder=Path(folder); data=json.loads((folder/'analysis.json').read_text())
    tags=('worker-1','worker-2'); result={}
    for name,group,field in (('frame_mean','frames','mean'),('frame_p95','frames','p95'),('cut_frame_p95','cut_frames','p95'),('gpu_p95','gpu','p95')):
        result[name]=statistics.median(data[tag][group][field] for tag in tags)
    result['reference_frame_mean']=statistics.median(data[tag]['frames']['mean'] for tag in ('sync-before','sync-after'))
    result['reference_cut_frame_p95']=statistics.median(data[tag]['cut_frames']['p95'] for tag in ('sync-before','sync-after'))
    for organ in ('Kidney','Liver'):
        samples=[]; queue_maxima=[]
        for tag in tags:
            paths=[p for p in folder.glob(tag+'.*.worker.csv') if organ in p.name]
            if len(paths)!=1: raise ValueError('Missing or duplicate organ trace: '+tag+' '+organ)
            samples.append([r for r in read_rows(paths[0]) if r['geometry']])
            trace_meta=Path(str(paths[0])+'.meta.txt').read_text()
            queue_maxima.append(int(re.search(r'^queue_max=(\d+)$',trace_meta,re.MULTILINE).group(1)))
        result[organ+'_visible_p95']=statistics.median(percentile(r['visible_latency_ms'] for r in rows) for rows in samples)
        result[organ+'_delay_frames_p95']=statistics.median(percentile(r['visible_frame']-r['enqueue_frame'] for r in rows) for rows in samples)
        result[organ+'_worker_execution_p95']=statistics.median(percentile(r['worker_cut_ms']+r['worker_surface_ms'] for r in rows) for rows in samples)
        result[organ+'_commit_p95']=statistics.median(percentile(r['commit_ms'] for r in rows) for rows in samples)
        result[organ+'_queue_depth']=max(queue_maxima)
    return result

def evaluate(candidate,baseline,policy):
    errors=invariant_errors(candidate,policy)
    baseline_errors=invariant_errors(baseline,policy)
    result={'replay_invariants_passed':not errors,'errors':errors,'baseline_errors':baseline_errors,
            'visual_review_required':True,'regression_tests_certified':False,
            'decision':'invalid_evidence','release_targets':{}}
    if errors or baseline_errors: return result
    current=metrics(candidate); original=metrics(baseline)
    comparisons={k:{'baseline':v,'candidate':current[k],'change_fraction':current[k]/v-1 if v else None} for k,v in original.items()}
    result['comparisons']=comparisons
    # Bracketing references and their separation detect environmental drift and highly unstable repetitions.
    a=json.loads((Path(candidate)/'analysis.json').read_text())
    reference_change=abs(comparisons['reference_frame_mean']['change_fraction'])
    reference_spread=abs(a['sync-before']['frames']['mean']/a['sync-after']['frames']['mean']-1)
    repetitions_spread=abs(a['worker-1']['frames']['mean']/a['worker-2']['frames']['mean']-1)
    drift=max(reference_change,reference_spread,repetitions_spread)
    result['environment_drift_fraction']=drift
    watch=tuple(k for k in current if not k.startswith('reference_'))
    regressions=[k for k in watch if comparisons[k]['change_fraction']>policy['maximum_regression_fraction']]
    wins=[k for k in ('cut_frame_p95','Kidney_visible_p95','Liver_visible_p95') if comparisons[k]['change_fraction']<=-policy['minimum_improvement_fraction']]
    result['regressions']=regressions; result['improvements']=wins
    if drift>policy['maximum_environment_drift_fraction']: result['decision']='inconclusive_environment'
    elif regressions: result['decision']='regression_review'
    elif wins: result['decision']='better_candidate_needs_review'
    else: result['decision']='inconclusive_no_clear_improvement'
    targets=policy['targets']
    mapping={'cut_frame_p95':'cut_frame_p95_ms','frame_p95':'whole_frame_p95_ms','gpu_p95':'gpu_p95_ms'}
    for organ in ('Kidney','Liver'):
        mapping.update({organ+'_visible_p95':'visible_p95_ms',organ+'_delay_frames_p95':'visible_p95_frames',
                        organ+'_worker_execution_p95':'worker_execution_p95_ms',organ+'_commit_p95':'commit_p95_ms',organ+'_queue_depth':'queue_depth'})
    result['release_targets']={k:{'measured':current[k],'target':targets[t],'passed':current[k]<=targets[t]} for k,t in mapping.items()}
    result['release_targets_passed']=all(r['passed'] for r in result['release_targets'].values())
    return result

def main():
    parser=argparse.ArgumentParser(); parser.add_argument('--candidate',type=Path,required=True)
    parser.add_argument('--baseline',type=Path,required=True); parser.add_argument('--policy',type=Path,required=True)
    parser.add_argument('--out',type=Path,required=True); args=parser.parse_args()
    result=evaluate(args.candidate,args.baseline,json.loads(args.policy.read_text()))
    args.out.mkdir(parents=True,exist_ok=True)
    (args.out/'decision.json').write_text(json.dumps(result,indent=2))
    lines=['# Cutting validation decision','', '**'+result['decision']+'**','',
           'Replay invariants: '+('passed' if result['replay_invariants_passed'] else 'failed')+'.',
           'This evaluator does not certify unrun regression tests, automatically promote code, or verify headset behavior. Visual review remains required.','']
    if 'comparisons' in result:
        lines+=['| Metric | Baseline | Candidate | Change |','|---|---:|---:|---:|']
        for key,row in result['comparisons'].items(): lines.append(f"| {key} | {row['baseline']:.3f} | {row['candidate']:.3f} | {100*row['change_fraction']:+.1f}% |")
        lines+=['','| Target | Measured | Budget | Pass |','|---|---:|---:|---|']
        for key,row in result['release_targets'].items(): lines.append(f"| {key} | {row['measured']:.3f} | {row['target']:.3f} | {row['passed']} |")
    lines+=['']+[ '- '+error for error in result['errors']+result['baseline_errors']]
    (args.out/'decision.md').write_text('\n'.join(lines),encoding='utf-8')
    print(result['decision'])
    return 2 if result['decision'] in ('invalid_evidence','regression_review') else 0

if __name__=='__main__': raise SystemExit(main())
