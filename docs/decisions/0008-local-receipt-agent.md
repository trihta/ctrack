# 0008 Local receipt agent with a bundled vision model
Date: 2026-12-21 · Status: accepted

Context: Users want receipt OCR without sending photos to a cloud service, and the server (1 GB VM) cannot run a vision model.
Options: OCR on the server (Tesseract/PaddleOCR) with hand-written parsing; OCR in the browser; a program on the user's own computer that pulls work from the server.
Decision: A pull-based agent (outgoing HTTPS only) shipped as one bundle per platform: the .NET agent, llama.cpp's llama-server, and Qwen3-VL-2B-Instruct (Q4_K_M, ~1.5 GB) with schema-constrained JSON output. Paired with a one-time code, authenticated with a hashed token, chosen per user, shareable with a community, revocable. Same repository as the server (shared contract and CI); separate GitHub releases.
Consequences: Photos stay on machines the users trust. Throughput depends on the owner's computer being on. Model and llama.cpp versions are pinned and smoke-tested in CI; bigger models can be plugged in through an OpenAI-compatible URL. Agents never see the ledger.
