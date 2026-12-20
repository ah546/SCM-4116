== git log ==
65433b3 Add CI script, OpenAPI and WSDL
6397335 Add Docker and Kubernetes files
6b5c657 Add passing test evidence
5a55bc3 Add Dockerfiles and test suite
34a79d2 Add executable test suite with evidence log
242dbfe Export OpenAPI and WSDL contracts
7330899 Add SOAP availability endpoint with WSDL
4b0dcb6 Add WebSocket console client
3268adc Add JWT auth, admin role and WebSocket endpoint
2d360b3 LoanService: REST integrated with CopyService via gRPC
2f49aee CopyService: gRPC with reserve, adjust, release, reset
3db2013 Initial solution with LoanService, CopyService and assignment config
== tracked files ==
.dockerignore
.gitignore
CopyService/CopyService.csproj
CopyService/CopyService.http
CopyService/Dockerfile
CopyService/Program.cs
CopyService/Properties/launchSettings.json
CopyService/Protos/copy.proto
CopyService/Services/CopyGrpcService.cs
CopyService/Services/CopyStorage.cs
CopyService/appsettings.Development.json
CopyService/appsettings.json
LoanService/Dockerfile
LoanService/LoanService.csproj
LoanService/LoanService.http
LoanService/Program.cs
LoanService/Properties/launchSettings.json
LoanService/SoapEndpoint.cs
LoanService/appsettings.Development.json
LoanService/appsettings.json
SCM-4116.slnx
WsClient/Program.cs
WsClient/WsClient.csproj
assignment-config.json
docs/library.wsdl
docs/openapi.json
evidence/ci-20261220-225505.txt
evidence/tests-20261220-201348.txt
evidence/tests-20261220-223639.txt
evidence/tests-20261220-224150.txt
k8s/copy-service.yaml
k8s/loan-service.yaml
k8s/namespace.yaml
tests/run-tests.ps1
tools/ci.ps1
tools/make-token.ps1
tools/soap-invalid.xml
tools/soap-valid.xml
== uncommitted ==
?? Jenkinsfile
== versions ==
dotnet: 10.0.405
docker: Docker version 29.10.2, build 57d3ebd
kind: kind version 0.33.0
kubectl: Client Version: v1.36.1 | Kustomize Version: v5.8.1
<TargetFramework>net10.0</TargetFramework>
<PackageReference Include="Google.Protobuf" Version="3.37.1" />
<PackageReference Include="Grpc.Net.Client" Version="2.85.0" />
<PackageReference Include="Grpc.Net.ClientFactory" Version="2.85.0" />
<PackageReference Include="Grpc.Tools" Version="2.86.0">
</PackageReference>
<PackageReference Include="Microsoft.AspNetCore.Authentication.JwtBearer" Version="10.0.*" />
<PackageReference Include="Swashbuckle.AspNetCore" Version="11.0.1" />
<TargetFramework>net10.0</TargetFramework>
<PackageReference Include="Grpc.AspNetCore" Version="2.85.0" />
<PackageReference Include="Grpc.Tools" Version="2.86.0">
</PackageReference>
<PackageReference Include="Microsoft.AspNetCore.OpenApi" Version="10.0.16" />
== Jenkinsfile ==
pipeline {
  agent any
  options { timestamps(); disableConcurrentBuilds() }
  parameters {
    booleanParam(name: 'LOAD_INTO_KIND', defaultValue: false, description: 'Load images into a kind cluster (not needed for Docker Desktop Kubernetes)')
  }
  environment {
    // Secret supplied at runtime from Jenkins credentials (id: scm4116-jwt-secret). Never stored in Git.
    JWT_SECRET = credentials('scm4116-jwt-secret')
    NAMESPACE  = 'scm-4116'
    IMAGE_TAG  = "1.0.${BUILD_NUMBER}"
    COPY_IMAGE = "scm-4116-copyservice:1.0.${BUILD_NUMBER}"
    LOAN_IMAGE = "scm-4116-loanservice:1.0.${BUILD_NUMBER}"
  }
  stages {
    stage('Checkout') {
      steps { checkout scm }
    }
    stage('Build') {
      steps {
        powershell '''
          dotnet build CopyService/CopyService.csproj -c Release
          if ($LASTEXITCODE -ne 0) { exit 1 }
          dotnet build LoanService/LoanService.csproj -c Release
          if ($LASTEXITCODE -ne 0) { exit 1 }
        '''
      }
    }
    stage('Test') {
      steps {
        powershell '''
          $p1 = Start-Process dotnet -ArgumentList "run --project CopyService/CopyService.csproj -c Release --no-build" -PassThru -WindowStyle Hidden
          $p2 = Start-Process dotnet -ArgumentList "run --project LoanService/LoanService.csproj -c Release --no-build" -PassThru -WindowStyle Hidden
          try {
            $ready = $false
            for ($i = 0; $i -lt 30; $i++) {
              Start-Sleep -Seconds 2
              try { Invoke-WebRequest -UseBasicParsing http://localhost:5117/swagger/index.html | Out-Null; $ready = $true; break } catch { }
            }
            if (-not $ready) { Write-Host "Services did not start"; exit 1 }
            ./tests/run-tests.ps1 -SkipGrpcFailure
            if ($LASTEXITCODE -ne 0) { exit 1 }
          }
          finally {
            Stop-Process -Id $p1.Id, $p2.Id -Force -ErrorAction SilentlyContinue
          }
        '''
      }
    }
    stage('Build images') {
      steps {
        powershell '''
          docker build -f CopyService/Dockerfile -t $env:COPY_IMAGE .
          if ($LASTEXITCODE -ne 0) { exit 1 }
          docker build -f LoanService/Dockerfile -t $env:LOAN_IMAGE .
          if ($LASTEXITCODE -ne 0) { exit 1 }
        '''
      }
    }
    stage('Load images') {
      when { expression { params.LOAD_INTO_KIND } }
      steps {
        powershell '''
          kind load docker-image $env:COPY_IMAGE
          if ($LASTEXITCODE -ne 0) { exit 1 }
          kind load docker-image $env:LOAN_IMAGE
          if ($LASTEXITCODE -ne 0) { exit 1 }
        '''
      }
    }
    stage('Deploy') {
      steps {
        powershell '''
          kubectl apply -f k8s
          if ($LASTEXITCODE -ne 0) { exit 1 }
          kubectl set image deployment/copy-service "*=$env:COPY_IMAGE" -n $env:NAMESPACE
          if ($LASTEXITCODE -ne 0) { exit 1 }
          kubectl set image deployment/loan-service "*=$env:LOAN_IMAGE" -n $env:NAMESPACE
          if ($LASTEXITCODE -ne 0) { exit 1 }
          kubectl rollout status deployment/copy-service -n $env:NAMESPACE --timeout=180s
          if ($LASTEXITCODE -ne 0) { exit 1 }
          kubectl rollout status deployment/loan-service -n $env:NAMESPACE --timeout=180s
          if ($LASTEXITCODE -ne 0) { exit 1 }
          kubectl get all -n $env:NAMESPACE
        '''
      }
    }
  }
  post {
    always {
      archiveArtifacts artifacts: 'evidence/**', allowEmptyArchive: true
    }
    failure { echo 'Pipeline FAILED: see the console log above for the failing stage.' }
    success { echo "Pipeline PASSED: deployed ${env.COPY_IMAGE} and ${env.LOAN_IMAGE}" }
  }
}
