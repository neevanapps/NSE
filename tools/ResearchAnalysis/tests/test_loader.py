import unittest, sys, os, json, shutil, tempfile, hashlib
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..'))
import pandas as pd
from nsr import eligibility as E
from nsr.loader import load_research_dataset, DatasetRefusal

def sha(p):
    return hashlib.sha256(open(p, 'rb').read()).hexdigest()

class LoaderFailsClosed(unittest.TestCase):
    D = '2026-09-10'
    def setUp(self):
        self.t = tempfile.mkdtemp(); self.addCleanup(shutil.rmtree, self.t)
        self.ds, self.mk = f'{self.t}/ds', f'{self.t}/mask'
        os.makedirs(f'{self.ds}/days/{self.D}'); os.makedirs(self.mk)
        names = ('rolling_windows_v3', 'bars_wide', 'futures_depth5_bars', 'options_depth5_bars_long', 'option_contract_bars_long')
        roll = pd.DataFrame({'bar_seq': [1, 2, 3], 'window_bars': [5, 5, 5], 'window_eligible': ['true'] * 3,
                             'fut_price_dir_raw': [1.0, -2.0, 3.0], 'fut_price_dir_num': [1.0, -2.0, 3.0], 'fut_price_dir_den': [100.0] * 3})
        for n in names: roll.to_csv(f'{self.ds}/days/{self.D}/nifty_{self.D}_{n}.csv', index=False)
        json.dump({'code': {'gitCommit': 'abc'}, 'exportedAtUtc': 'T', 'schemaVersion': 's', 'days': [{'date': self.D}]}, open(f'{self.ds}/manifest.json', 'w'))
        mask = pd.DataFrame({'date': self.D, 'bar_seq': [1, 2, 3], 'window_bars': 5, 'integrity_eligible': [1, 1, 0], 'lump_free': [1, 0, 1], 'cc8_strict': 0, 'cc8_broad': 0, 'dte_calendar_days': 0, 'universe_contracts': 40})
        for m in E.METRICS: mask['sup_' + m] = 1
        mask.to_csv(f'{self.mk}/eligibility_mask_v2.csv', index=False)
        self.reg, self.man = f'{self.t}/reg.json', f'{self.t}/man.json'
        json.dump({'sessions': []}, open(self.reg, 'w')); json.dump({'partitions': {'development': [self.D]}}, open(self.man, 'w'))
        self.write_prov()
    def write_prov(self, **over):
        prov = {'schema': E.MASK_SCHEMA, 'rule_version': E.RULE_VERSION,
                'dataset': {'manifest_sha256': sha(f'{self.ds}/manifest.json'), 'git_commit': 'abc', 'exported_at_utc': 'T', 'dates': [self.D]},
                'mask': {'sha256': sha(f'{self.mk}/eligibility_mask_v2.csv')},
                'days': {self.D: {'files_sha256': {n: sha(f'{self.ds}/days/{self.D}/nifty_{self.D}_{n}.csv') for n in ('rolling_windows_v3', 'bars_wide', 'futures_depth5_bars', 'options_depth5_bars_long', 'option_contract_bars_long')}}}}
        for k, v in over.items(): prov[k] = v
        json.dump(prov, open(f'{self.mk}/eligibility_provenance_v2.json', 'w'))
    def load(self, **kw): return load_research_dataset(self.ds, self.mk, self.reg, self.man, **kw)
    def test_valid_dataset_loads_and_sample_uses_mask_only(self):
        d = self.load()
        self.assertEqual(d.sample('f_price', strict=False).tolist(), [True, True, False])    # window_eligible is 'true' on all three rows but the mask excludes row 3
        self.assertEqual(d.sample('f_price', strict=True).tolist(), [True, False, False])
        self.assertEqual(d.score_input('f_price').round(6).tolist(), [1.0, -2.0, 3.0])
    def test_microdev_uses_display_convention_and_only_those_four(self):
        self.assertEqual(sorted(E.DISPLAY_INVERTED), ['f_md5', 'f_md_l1', 'o_md5', 'o_md_l1'])
        d = self.load(); d.df['fut_microdev5_raw'] = [0.5, -0.25, 1.0]
        self.assertEqual(d.score_input('f_md5').tolist(), [-0.5, 0.25, -1.0]); self.assertEqual(d.score_input('f_md5', 'raw').tolist(), [0.5, -0.25, 1.0])
        self.assertEqual(d.score_input('f_price').tolist(), d.score_input('f_price', 'raw').tolist())
    def test_missing_mask_refuses_instead_of_falling_back(self):
        os.remove(f'{self.mk}/eligibility_mask_v2.csv')
        with self.assertRaises(DatasetRefusal): self.load()
    def test_missing_provenance_refuses(self):
        os.remove(f'{self.mk}/eligibility_provenance_v2.json')
        with self.assertRaises(DatasetRefusal): self.load()
    def test_duplicate_keys_refuse(self):
        p = f'{self.mk}/eligibility_mask_v2.csv'; m = pd.read_csv(p); pd.concat([m, m.iloc[[0]]]).to_csv(p, index=False); self.write_prov()
        with self.assertRaisesRegex(DatasetRefusal, 'duplicated'): self.load()
    def test_missing_key_column_refuses(self):
        p = f'{self.mk}/eligibility_mask_v2.csv'; pd.read_csv(p).drop(columns=['bar_seq']).to_csv(p, index=False); self.write_prov()
        with self.assertRaisesRegex(DatasetRefusal, 'missing columns'): self.load()
    def test_incompatible_version_refuses(self):
        self.write_prov(rule_version='research-eligibility-rules-v1')
        with self.assertRaisesRegex(DatasetRefusal, 'incompatible'): self.load()
    def test_unmatched_rows_refuse(self):
        p = f'{self.mk}/eligibility_mask_v2.csv'; pd.read_csv(p).iloc[:2].to_csv(p, index=False); self.write_prov()
        with self.assertRaisesRegex(DatasetRefusal, 'unmatched'): self.load()
    def test_unauthorized_session_refuses(self):
        json.dump({'partitions': {'development': []}}, open(self.man, 'w'))
        with self.assertRaisesRegex(DatasetRefusal, 'unauthorized'): self.load()
    def test_session_not_covered_by_mask_refuses(self):
        json.dump({'partitions': {'development': [self.D, '2026-09-11']}}, open(self.man, 'w'))
        with self.assertRaisesRegex(DatasetRefusal, 'not covered'): self.load(sessions=['2026-09-11'])
    def test_dataset_identity_mismatch_refuses(self):
        m = json.load(open(f'{self.ds}/manifest.json')); m['code']['gitCommit'] = 'zzz'; json.dump(m, open(f'{self.ds}/manifest.json', 'w'))
        with self.assertRaisesRegex(DatasetRefusal, 'identity'): self.load()
    def test_tampered_mask_refuses(self):
        p = f'{self.mk}/eligibility_mask_v2.csv'; open(p, 'a').write('\n')
        with self.assertRaisesRegex(DatasetRefusal, 'hash'): self.load()
    def test_tampered_dataset_file_refuses(self):
        open(f'{self.ds}/days/{self.D}/nifty_{self.D}_rolling_windows_v3.csv', 'a').write('\n')
        with self.assertRaisesRegex(DatasetRefusal, 'recorded hash'): self.load()

if __name__ == '__main__': unittest.main()
