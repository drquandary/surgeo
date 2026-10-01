import csv
import json
import shutil
import tempfile
import unittest
from pathlib import Path
from PIL import Image
from evaluate import evaluate,invariant_errors

ROOT=Path(__file__).resolve().parent
POLICY=json.loads((ROOT/'policy.json').read_text())
BASELINE=Path(POLICY['baseline'])

class EvaluationTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory(); self.folder=Path(self.temp.name)
        for file in BASELINE.iterdir():
            if file.is_file(): shutil.copyfile(file,self.folder/file.name)
    def tearDown(self): self.temp.cleanup()
    def test_unchanged_baseline_is_inconclusive_and_misses_release_targets(self):
        result=evaluate(self.folder,BASELINE,POLICY)
        self.assertEqual([],result['errors']); self.assertEqual('inconclusive_no_clear_improvement',result['decision'])
        self.assertFalse(result['release_targets_passed']); self.assertFalse(result['regression_tests_certified'])
        self.assertEqual(5,result['comparisons']['Kidney_queue_depth']['baseline'])
        self.assertEqual(4,result['comparisons']['Liver_queue_depth']['baseline'])
    def test_missing_global_queue_maximum_cannot_pass(self):
        path=next(self.folder.glob('worker-1.*.worker.csv.meta.txt'))
        path.write_text('trace_overflow=False\nworker_failed=False\n')
        self.assertEqual('invalid_evidence',evaluate(self.folder,BASELINE,POLICY)['decision'])
    def test_nonfinite_gpu_timing_cannot_pass(self):
        path=self.folder/'worker-1.gpu.csv'
        with path.open(newline='') as f: reader=csv.DictReader(f); fields=reader.fieldnames; rows=list(reader)
        rows[0]['gpu_frame_ms']='nan'
        with path.open('w',newline='') as f: writer=csv.DictWriter(f,fieldnames=fields); writer.writeheader(); writer.writerows(rows)
        self.assertEqual('invalid_evidence',evaluate(self.folder,BASELINE,POLICY)['decision'])
    def test_missing_trace_cannot_pass(self):
        next(self.folder.glob('worker-1.*.worker.csv')).unlink()
        self.assertEqual('invalid_evidence',evaluate(self.folder,BASELINE,POLICY)['decision'])
    def test_unfinished_geometry_or_nan_cannot_pass(self):
        trace=next(self.folder.glob('worker-1.*.worker.csv'))
        with trace.open(newline='') as f: reader=csv.DictReader(f); fields=reader.fieldnames; rows=list(reader)
        row=next(r for r in rows if r['geometry']=='1'); row['visible_frame']='-1'; row['visible_latency_ms']='nan'
        with trace.open('w',newline='') as f: writer=csv.DictWriter(f,fieldnames=fields); writer.writeheader(); writer.writerows(rows)
        self.assertEqual('invalid_evidence',evaluate(self.folder,BASELINE,POLICY)['decision'])
    def test_blank_capture_cannot_pass(self):
        Image.new('RGB',(1600,900)).save(self.folder/'worker-1.png')
        self.assertTrue(any('uniform' in e for e in invariant_errors(self.folder,POLICY)))
    def test_regression_and_environment_drift_are_distinct(self):
        path=self.folder/'analysis.json'; data=json.loads(path.read_text())
        for tag in ('worker-1','worker-2'): data[tag]['cut_frames']['p95']*=1.25
        path.write_text(json.dumps(data))
        self.assertEqual('regression_review',evaluate(self.folder,BASELINE,POLICY)['decision'])
        for tag in ('sync-before','sync-after'): data[tag]['frames']['mean']*=1.25
        path.write_text(json.dumps(data))
        self.assertEqual('inconclusive_environment',evaluate(self.folder,BASELINE,POLICY)['decision'])

if __name__=='__main__': unittest.main()
