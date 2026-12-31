FROM python:3.12-slim-bookworm

ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 PIP_DISABLE_PIP_VERSION_CHECK=1 OMP_NUM_THREADS=2 OPENBLAS_NUM_THREADS=1

WORKDIR /app
COPY requirements.txt ./
RUN pip install --no-cache-dir -r requirements.txt
COPY app.py classifier.py ./
RUN chmod 644 app.py classifier.py

USER 65532:65532
EXPOSE 18765
CMD ["python", "-m", "uvicorn", "app:app", "--host", "0.0.0.0", "--port", "18765", "--limit-concurrency", "12", "--no-access-log"]
