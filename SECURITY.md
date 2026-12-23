# Security policy

Prism Gateway carries the credentials of model providers and the content of every model call of the products that use it, and it keeps tenants apart. We therefore put a security report at the head of the queue. This page covers:

- How to report a vulnerability.
- What happens next.
- Which versions get fixes.
- What is in scope.

## Reporting a vulnerability

**Do not open a public issue, discussion or pull request for a vulnerability.**

Report it privately through GitHub's private vulnerability reporting on [oss-brewers/Prism-AI](https://github.com/oss-brewers/Prism-AI). On the repository's **Security** tab, choose **Report a vulnerability**. The report reaches the maintainers only.

If you cannot use GitHub's private reporting, open an issue that asks for a private contact. Put no detail of the problem in it. A maintainer will reply with a private channel.

Please include:

- The version, package or commit you tested, and how the gateway was hosted: embedded in a product, the reference host, or the `prism-gateway` tool.
- What an attacker needs (a tenant, a management permission, a network position, a provider under their control) and what they gain.
- The steps to reproduce, with requests and configuration, or a proof of concept.
- Whether you have shared the finding with anyone else.

Never include a real credential, or content from a deployment you do not own. The scripted provider of `PrismAI.Gateway.Testing` and a local PostgreSQL are enough to reproduce most problems.

## What happens next

| Step | Target |
|---|---|
| We acknowledge the report | 3 working days |
| We confirm or rule out the problem, and give it a severity (CVSS 4.0) | 10 working days |
| A fix is released: critical and high | 30 days from confirmation |
| A fix is released: medium and low | The next scheduled release, at most 90 days |
| We publish a GitHub security advisory, with a CVE where one applies, and credit the reporter if they wish | With the fix |

We keep the reporter informed at each step. If a fix needs longer, we say why and agree a new date with the reporter before the 90 days are over.

## Coordinated disclosure

We ask reporters not to publish details until the fix is released, or until 90 days from the report, whichever comes first.

We will not take legal action against research that keeps to this policy. That means research that:

- Tests only deployments the researcher owns or is permitted to test.
- Avoids harm to data and service.
- Reports what it finds to us first.

## Supported versions

| Version | Security fixes |
|---|---|
| The latest minor release of the `PrismAI.Gateway.*` packages | Yes |
| The minor release before it | Critical and high fixes, for six months after its successor ships |
| Older releases, pre-releases and builds from a branch | No |

No release has shipped yet. Until the first one does, reports against `master` are welcome and are fixed on `master`.

## In scope

- The packages built from `Prism-Gateway/src`:
  - The abstractions and the engine.
  - The Anthropic, OpenAI and Ollama providers.
  - The PostgreSQL stores and their migrations.
  - The tokenizers.
  - The testing and conformance packages.
  - The HTTP server.
  - The `prism-gateway` tool.
- The reference host, `Prism.Gateway.Host`, and its container image.
- The build and release scripts under `Prism-Gateway/build`.

Of particular interest:

- One tenant reaching another's data, credential or quota.
- A credential reaching a log, span, record, export or error.
- A tenant's endpoint reaching the deployment's network.
- A check that fails open.

Out of scope:

- Vulnerabilities of a model provider's own service.
- Social engineering.
- Denial of service by sheer volume against a deployment without the documented rate limits and quotas.
- Findings that need the operator to act against their own deployment, such as configuring `AuthorizeAllForDevelopment` in production or turning off TLS for a connection.

## How the gateway is hardened

- **The threat model:** design 06, section 13 ([design/06-tenancy-and-security.md](../design/Prism-Gateway/design/06-tenancy-and-security.md#13-threat-model)). Its review against the built component is in [build/release/records/](build/release/records/).
- **Running the gateway safely:** [docs/guides/security.md](docs/guides/security.md) and [docs/operations.md](docs/operations.md).
- **What fails closed, every timeout, and what leaves the deployment:** [docs/reference/inventories.md](docs/reference/inventories.md).
