FROM python:3.14-slim
COPY . /simulator/
RUN if [ -f /simulator/ca.crt ]; then export PIP_CERT=/simulator/ca.crt; fi; pip install --no-cache-dir aiohttp==3.14.5
EXPOSE 8001 8002 9197 8099 9/udp
CMD ["python", "-u", "/simulator/samsungtv_simulator.py"]
