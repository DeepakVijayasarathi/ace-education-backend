// ACE Education (I) backend: test, build, put live, check, and go back to the previous version if the check fails.
// Runs on the ACE server's Jenkins (set up in ace-education-backend/deploy/server). Addresses and secrets
// are in /opt/ace/.env on the server, never here.
pipeline {
    agent any
    options { disableConcurrentBuilds(); timestamps(); timeout(time: 60, unit: 'MINUTES') }
    triggers { pollSCM('H/2 * * * *') }
    environment { COMPOSE = 'docker compose -f /opt/ace/docker-compose.yml --env-file /opt/ace/.env' }

    stages {
        // A failing test stops here, before the running version is touched.
        stage('Test') {
            steps {
                sh '''
docker build -t ace-api:test -f - . <<'EOF'
FROM mcr.microsoft.com/dotnet/sdk:9.0
WORKDIR /src
COPY . .
RUN dotnet test iucs.ace.tests/iucs.ace.tests.csproj -c Release
EOF
'''
            }
        }
        stage('Build') {
            steps {
                sh 'docker tag ace-api:latest ace-api:previous 2>/dev/null || true'
                sh 'docker build -t ace-api:latest -f iucs.ace.api/Dockerfile .'
            }
        }
        stage('Deploy') {
            steps {
                script {
                    def live = { sh(returnStatus: true, script: '''
                        $COMPOSE up -d --force-recreate api
                        for i in $(seq 1 45); do
                            curl -fsS -m 5 http://api:8080/health >/dev/null 2>&1 && exit 0
                            sleep 2
                        done
                        $COMPOSE logs --tail 60 api
                        exit 1''') == 0 }
                    if (!live()) {
                        if (sh(returnStatus: true, script: 'docker tag ace-api:previous ace-api:latest') == 0) { live() }
                        error('The new version did not answer. The previous one, if any, was put back; the reason is in the log above.')
                    }
                }
            }
        }
    }
    post { always { sh 'docker rmi ace-api:test >/dev/null 2>&1 || true; docker image prune -f >/dev/null'; cleanWs() } }
}
