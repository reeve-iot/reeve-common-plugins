FROM python:3.13-slim
WORKDIR /sim
COPY requirements.txt pyatv-source.txt /sim/
RUN pip install --no-cache-dir -r requirements.txt \
    && pip download --no-deps --no-binary :all: --require-hashes -r pyatv-source.txt -d /tmp/source \
    && tar -xzf /tmp/source/pyatv-0.18.0.tar.gz -C /tmp/source \
    && mv /tmp/source/pyatv-0.18.0/tests /sim/tests \
    && rm -rf /tmp/source
COPY apple_tv_simulator.py /sim/
EXPOSE 8080
CMD ["python", "/sim/apple_tv_simulator.py"]
