# Test Data Notice

Real-person photographs (`sample_adult_a.jpg` and `sample_adult_b.jpg`, formerly copied from the FairFace dataset) were removed from the repository in v1.3.0 so no real individual's photograph is committed to Git.

- Unit and integration tests use procedurally generated synthetic images and known-answer numeric fixtures.
- Real-model ONNX end-to-end tests (`Category=FaceModels`) validate all six pinned models' SHA-256 digests, session loading, zero-FP blank detection, and batched-vs-single mathematical equivalence on synthetic crops, and optionally exercise real portraits when the pinned FairFace validation split is downloaded locally under `artifacts/face-eval/datasets/` via `python tools/FaceEval/fetch_eval_data.py` (git-ignored).
