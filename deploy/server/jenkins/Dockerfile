FROM docker:29-cli AS docker
FROM jenkins/jenkins:lts-jdk21
USER root
COPY --from=docker /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker /usr/local/libexec/docker/cli-plugins /usr/local/libexec/docker/cli-plugins
RUN git config --system --add safe.directory '*'
RUN jenkins-plugin-cli --plugins configuration-as-code job-dsl workflow-aggregator pipeline-graph-view git timestamper ws-cleanup
