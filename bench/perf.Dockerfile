FROM docker.io/library/fedora:41

RUN dnf install -y perf && dnf clean all

ENTRYPOINT ["perf"]
