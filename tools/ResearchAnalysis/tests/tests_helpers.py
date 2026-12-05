import numpy as np, pandas as pd

def obs(sessions, per=40, bucket=None, scale=1.0, seed=0):
    rng = np.random.default_rng(seed); rows = []
    for i, s in enumerate(sessions):
        x = rng.normal(0, scale, per)
        for j in range(per): rows.append({'date': s, 'bar_seq': j + 1, 'dte_bucket': (bucket or {}).get(s, 'DTE2+'), 'x': x[j]})
    return pd.DataFrame(rows)

