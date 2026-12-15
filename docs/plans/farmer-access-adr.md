# ADR: Farmer access and received spray declarations

Status: implemented baseline, 2026-12-14; deployment is separate and unconfirmed.

Farmer is a distinct authenticated role with no OrganizationId. It does not inherit staff tenant access, farms.write, purchases.write, stock, lab, financial or export permissions. Six existing internal role/organization rules remain unchanged.

A Farmer account can have explicit company-scoped links to multiple existing farmer records, and dated assignments to the linked farmer's plot-seasons. Company staff invite a verified signed-in account using an email-bound one-use token, displayed once for secure manual sharing. No automatic email or linking by contact match occurs. Invitation hashes are stored; raw secrets are not retained in events or idempotency payloads. Revoked links/assignments immediately stop access on the next API request.

Farmer sends an immutable submission revision, separate from the official staff declaration. Purchasing Staff review the current version, request more information, reject it, accept it, or link an existing same-plot/date declaration. A single transaction creates the official record, attribution event, review history and idempotency result. Acceptance means received information, not verified scientific truth or MRL compliance. Historical revisions and decisions are append-only. Correction requests remain PENDING and do not edit accepted official facts.

Online-only initial Farmer UI, leveraging current session/CSRF. Existing staff input and intake remain available without a Farmer account. No global multi-organization rewrite, financial access, public portal or offline Farmer outbox is included.
