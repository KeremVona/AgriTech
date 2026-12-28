# The ML service for hosting, CPU only. The weights and the private plantml package must never be in this image
# (licence, see README): the server mounts them read-only at /model.
FROM python:3.12-slim

WORKDIR /app
COPY requirements-hosting.txt .
RUN pip install --no-cache-dir -r requirements-hosting.txt
COPY . .

ENV PYTHONUNBUFFERED=1 \
    PYTHONPATH=/model/src \
    HF_HOME=/model/hf \
    HF_HUB_OFFLINE=1 \
    PLANTML_SYSTEM=/model/configs/final_system.yaml \
    PLANTML_THRESHOLDS=/model/configs/inference.yaml \
    PLANTML_RUNS_DIR=/model/runs \
    PLANTML_DEVICE=cpu

RUN useradd --create-home app
USER app
EXPOSE 8000
HEALTHCHECK --interval=30s --timeout=10s --start-period=300s --retries=5 \
  CMD ["python", "-c", "import urllib.request as u; u.urlopen('http://127.0.0.1:8000/health/ready', timeout=8)"]
# Photos are analysed one at a time; more than 20 open requests get a 503 instead of filling the memory.
CMD ["uvicorn", "main:app", "--host", "0.0.0.0", "--port", "8000", "--limit-concurrency", "20"]
