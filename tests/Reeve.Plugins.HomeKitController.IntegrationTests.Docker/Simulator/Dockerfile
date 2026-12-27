FROM python:3.13-slim
COPY requirements.txt /sim/requirements.txt
RUN pip install --no-cache-dir -r /sim/requirements.txt
COPY hap_simulator.py /sim/hap_simulator.py
EXPOSE 51826 8080
CMD ["python", "/sim/hap_simulator.py"]
