FROM ghcr.io/aquasecurity/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36
USER 0
RUN mkdir -p /cache/tmp && chown -R 65532:65532 /cache
USER 65532:65532
