# SCM Lab - Assignment 4116 (Library: Loan / Copy availability)

Author: GitHub `ah546`

## 1. Assignment data

| Item | Value |
|---|---|
| Assignment number (N) | 4116 |
| Project | Library: loan / copy availability |
| Resources and initial capacities | `4116-R1` = 4136, `4116-R2` = 4141, `4116-R3` = 4146 |
| Business rule limit | A borrower may hold at most 3 active copies in total (across all resources) |
| Kubernetes namespace | `scm-4116` |
| Image names | `copy-service-4116:1.0`, `loan-service-4116:1.0` |

The same values are stored in `assignment-config.json`.

## 2. Architecture

~~~text
Client --REST / SOAP / WebSocket (JWT)--> LoanService (Service A) --gRPC--> CopyService (Service B)
~~~

- **LoanService (Service A)** owns the loan transactions. REST `/api/loans`, SOAP `/soap/availability` (WSDL at `?wsdl`) and WebSocket `/ws`. Port 5117 locally, 8080 in the container.
- **CopyService (Service B)** owns the capacity and exposes gRPC (h2c) on port 5140. It is never published outside the Docker network or the cluster. A plain HTTP port 5139 is used only for internal debugging.
- Storage is in memory, one replica per service. `POST /api/reset` (admin only) restores the initial data in both services.
- Contracts: `CopyService/Protos/copy.proto`, `docs/library.wsdl`, `docs/openapi.json`.

## 3. Dependency versions

Tools: .NET SDK 10.0.405 (`net10.0`), Docker 29.10.2, kind 0.33.0, kubectl client v1.36.1, PowerShell on Windows.

NuGet packages:

| Project | Package | Version |
|---|---|---|
| LoanService | Google.Protobuf | 3.37.1 |
| LoanService | Grpc.Net.Client | 2.85.0 |
| LoanService | Grpc.Net.ClientFactory | 2.85.0 |
| LoanService | Grpc.Tools | 2.86.0 |
| LoanService | Microsoft.AspNetCore.Authentication.JwtBearer | 10.0.* (latest 10.0 patch) |
| LoanService | Swashbuckle.AspNetCore | 11.0.1 |
| CopyService | Grpc.AspNetCore | 2.85.0 |
| CopyService | Grpc.Tools | 2.86.0 |
| CopyService | Microsoft.AspNetCore.OpenApi | 10.0.16 |

## 4. Local setup

The JWT secret is never stored in Git. It is supplied at runtime (environment variable locally, Kubernetes Secret in the cluster). Use any value of at least 32 characters.

~~~powershell
# Terminal 1 - CopyService
cd CopyService
dotnet run

# Terminal 2 - LoanService
$env:JWT_SECRET = "<secret of at least 32 characters>"
cd LoanService
dotnet run
~~~

Swagger UI (development only): http://localhost:5117/swagger

## 5. Token generation and security

`tools/make-token.ps1` creates dummy HS256 tokens (issuer `scm-4116-auth`, audience `scm-4116-loan-api`, claims `sub`, `role`, `exp`). Use the same secret as LoanService.

~~~powershell
$env:JWT_SECRET = "<same secret>"
$admin = .\tools\make-token.ps1 -Role admin
$user  = .\tools\make-token.ps1 -Role user
$old   = .\tools\make-token.ps1 -Role admin -Minutes -5   # expired token for negative tests
~~~

The signature, expiry, issuer and audience are validated. Missing, malformed or invalid tokens return 401.

| Endpoint | Access |
|---|---|
| `GET /api/loans`, `GET /api/loans/{id}`, `GET /api/resources/{id}/availability`, `POST /api/loans` | any valid token |
| `PUT /api/loans/{id}`, `DELETE /api/loans/{id}`, `POST /api/reset` | admin only (403 for a valid non-admin token) |
| WebSocket `/ws` handshake | any valid token, sent in the `Authorization` header |
| `GET /` | anonymous |
| SOAP `/soap/availability` | anonymous, internal only (reachable through port-forwarding) |

## 6. Using the APIs

REST (error codes: 400 validation or business-rule limit, 404 not found, 409 insufficient capacity, 503 CopyService unavailable and nothing is recorded):

~~~powershell
curl.exe -s -X POST -H "Authorization: Bearer $user" -H "Content-Type: application/json" -d '{\"borrowerId\":\"b1\",\"resourceId\":\"4116-R1\",\"quantity\":2}' http://localhost:5117/api/loans
curl.exe -s -H "Authorization: Bearer $user" http://localhost:5117/api/resources/4116-R1/availability
~~~

SOAP 1.1 (read-only availability, obtained from CopyService through gRPC; invalid input returns a SOAP Fault):

~~~powershell
curl.exe -s "http://localhost:5117/soap/availability?wsdl"
curl.exe -s -H "Content-Type: text/xml; charset=utf-8" -H "SOAPAction: http://scm4116.example.com/library/GetAvailability" --data-binary "@tools\soap-valid.xml" http://localhost:5117/soap/availability
~~~

WebSocket console client (type `subscribe 4116-R1`, then create or cancel loans over REST):

~~~powershell
cd WsClient
dotnet run -- $user
~~~

Events: `loan.created`, `loan.updated`, `loan.cancelled`, each with `transactionId`, `resourceId` and `remainingCapacity`.

## 7. Tests

~~~powershell
$env:JWT_SECRET = "<same secret>"
.\tests\run-tests.ps1                    # full suite, pauses so you can stop and start CopyService
.\tests\run-tests.ps1 -SkipGrpcFailure   # without the manual gRPC failure step
~~~

The suite covers JWT (missing, malformed, expired, wrong signature, issuer and audience, 403 for non-admin), REST CRUD, business-rule boundaries, insufficient capacity (R1 filled to 0), SOAP and SOAP Fault, WebSocket handshake, subscription and events, and gRPC failure (503, state unchanged). It also verifies that rejected operations leave the state unchanged. Full run: 74 passed, 0 failed (`evidence/tests-20261220-201348.txt`).

## 8. Docker

~~~powershell
docker build -f CopyService/Dockerfile -t copy-service-4116:1.0 .
docker build -f LoanService/Dockerfile -t loan-service-4116:1.0 .
docker network create scm-4116-net
docker run -d --name copy-service --network scm-4116-net copy-service-4116:1.0
docker run -d --name loan-service --network scm-4116-net -p 5117:8080 -e JWT_SECRET=$env:JWT_SECRET -e CopyService__Address=http://copy-service:5140 loan-service-4116:1.0
~~~

CopyService is not published to the host.

## 9. Kubernetes (kind)

~~~powershell
kind create cluster --name scm-4116
kind load docker-image copy-service-4116:1.0 loan-service-4116:1.0 --name scm-4116
kubectl apply -f k8s/namespace.yaml
kubectl create secret generic scm-4116-secrets --namespace scm-4116 --from-literal=JWT_SECRET=$env:JWT_SECRET
kubectl apply -f k8s/copy-service.yaml -f k8s/loan-service.yaml
kubectl rollout status deployment/copy-service -n scm-4116
kubectl rollout status deployment/loan-service -n scm-4116
kubectl port-forward -n scm-4116 service/loan-service 5117:8080
~~~

Each service has one Deployment (1 replica) and one ClusterIP Service in namespace `scm-4116`. The CopyService address comes from the runtime variable `CopyService__Address=http://copy-service:5140` and the JWT secret from the Secret `scm-4116-secrets` (created with `kubectl`, not stored in Git).

Pod replacement demo:

~~~powershell
kubectl delete pod -n scm-4116 -l app=copy-service
kubectl get pods -n scm-4116 -w
~~~

Storage is in memory, so a replaced pod starts from the initial data. Call `POST /api/reset` (admin) afterwards to realign both services.

## 10. Automation script

`tools/ci.ps1` is a local automated build/test/deploy script (manual trigger). It runs from the current Git commit and stops at the first failing step:

1. Checks Docker and that the kubectl context is the kind cluster `kind-scm-4116`, and records the commit hash.
2. Builds both services (Release).
3. Starts both services locally and runs the full test suite (`tests/run-tests.ps1 -SkipGrpcFailure`).
4. Only after the tests pass: builds both Docker images tagged with the commit hash (`copy-service-4116:<hash>`, `loan-service-4116:<hash>`) and loads them into kind.
5. Creates the namespace and the Secret (from `$env:JWT_SECRET`), applies the manifests with the new image tags and waits for the rollouts. This is a rolling update from the previous image.
6. Smoke test through a port-forward: reads the availability of `4116-R1` from the cluster (expects capacity 4136).

~~~powershell
$env:JWT_SECRET = "<same secret>"
.\tools\ci.ps1
~~~

Requires Docker Desktop running, the kind cluster `scm-4116` and free local ports 5117, 5139, 5140 and 5118. Execution log: `evidence/ci-20261221-010254.txt` (result: CI PASSED).

## 11. Evidence

Labelled logs are in `evidence/`:

- `tests-20261220-201348.txt`: full API and security test run, 74 passed, 0 failed.
- `ci-20261221-010254.txt`: pipeline run (build, tests, image build and load, deployment, smoke test).
- `deployment-kubectl.txt`: state of the Kubernetes deployment (pods, services, images).
## 12. Sources of external code

- Project scaffolding generated by the official `dotnet new webapi` and `dotnet new console` templates.
- NuGet packages listed in section 3.
- Dockerfiles and Kubernetes manifests follow the patterns in the official Docker, .NET and Kubernetes documentation.
- AI assistance: I used Claude (Anthropic) as a coding assistant to help write and debug parts of the code, scripts and this README. I ran, tested and reviewed the results myself.

## 13. Known limitations

- In-memory storage, one replica per service; state is lost on restart.
- HTTP, h2c and ws without TLS, for isolated local development only.
- SOAP endpoints and the CopyService debug port 5139 are unauthenticated and internal only.

