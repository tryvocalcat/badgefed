---
title: ActivityPub Testing
description: A .NET 10 SDK and command-line toolkit for reusable ActivityPub implementation checks.
---

## Start here

Use the SDK in your tests or the `aptest` command in your terminal and CI.
No database, server configuration, account, or UI is required to use the toolkit.
It targets .NET 10 LTS and has no dependency on BadgeFed or a test framework.

From the repository root, with the .NET 10 SDK installed:

```powershell
dotnet run --project .\src\ActivityPub.Testing.Cli -- --help
dotnet run --project .\src\ActivityPub.Testing.Cli -- validate .\src\ActivityPub.Testing\actor.example.json --kind actor
dotnet run --project .\src\ActivityPub.Testing.Cli -- check https://social.example/users/alice
```

Replace the example URL with an actor on your implementation. `check` discovers
the actor's outbox. It never writes to the remote server.

## Install the command

Build the tool locally; publishing to NuGet is not required:

```powershell
dotnet pack .\src\ActivityPub.Testing.Cli --configuration Release
dotnet tool install --global ActivityPub.Testing.Cli --version 1.0.0 --add-source .\src\ActivityPub.Testing.Cli\bin\Release
aptest --help
```

The tool package bundles its SDK dependency. The SDK can also be packaged
independently with `dotnet pack .\src\ActivityPub.Testing`.

## Commands

```powershell
aptest check https://social.example/users/alice
aptest outbox https://social.example/users/alice/outbox --max-pages 5 --max-items 50
aptest validate .\actor.json --kind actor
aptest validate .\outbox.json --kind outbox
aptest validate .\create.json --kind activity
Get-Content .\actor.json -Raw | aptest validate - --kind actor
aptest check https://social.example/users/alice --json --strict
```

* `--json` writes only the report to stdout; usage and file errors go to stderr
* `--strict` treats warnings, including incomplete coverage, as a failing exit
* `--max-pages` bounds collection documents, including the root (default 3)
* `--max-items` bounds dereferenced activity links across those pages (default 20)
* `--timeout` sets the per-request deadline in seconds, including body reads (default 10)
* Ctrl+C cancels the run

HTTP transport failures are report findings, not usage errors. Exit codes:

| Code | Meaning                                              |
|------|------------------------------------------------------|
| 0    | Checked requirements passed (warnings allowed)        |
| 1    | Errors, or warnings when `--strict` is enabled         |
| 2    | Invalid command arguments or an unreadable input file |
| 130  | Cancelled                                            |

JSON reports have `isValid`, `hasWarnings`, `documentsChecked`, and `issues`.
Each issue contains a stable `code`, `severity` (`error` or `warning`), `path`,
actionable `message`, and `specification` reference. `isValid` describes checked
requirements only; it remains true for a warning-only report even in strict mode.

## Reuse the SDK in tests

Add a project reference without adopting a new test framework:

```powershell
dotnet add .\src\BadgeFed.Tests\BadgeFed.Tests.csproj reference .\src\ActivityPub.Testing\ActivityPub.Testing.csproj
```

Validate a serialized response offline:

```csharp
using ActivityPub.Testing;
using System.Text.Json;
using Xunit;

var report = ActivityPubValidator.Validate(actorJson, DocumentKind.Actor);
Assert.True(report.IsValid, JsonSerializer.Serialize(report));
```

Or reuse HTTP checks with any `HttpClient`, including an in-process test server:

```csharp
var probe = new ActivityPubProbe(httpClient, new ProbeOptions
{
    MaxPages = 5,
    MaxItems = 50,
    MaxResponseBytes = 1024 * 1024,
    RequestTimeout = TimeSpan.FromSeconds(10)
});
var report = await probe.CheckActorAsync(actorUri, cancellationToken);
Assert.True(report.IsValid, JsonSerializer.Serialize(report));
Assert.False(report.HasWarnings, JsonSerializer.Serialize(report));
```

The caller owns the client. A probe does not modify its default headers or dispose
it. Cancellation propagates; network errors, invalid JSON, and checked protocol
violations become report issues. Programming errors such as invalid options throw.
There is no assertion-library dependency and no console IO in the SDK.

## What is checked

The initial compact-JSON profile checks:

* ActivityStreams context, absolute HTTP(S) identifiers, and document shapes
* Built-in actor types, inbox/outbox references, and a username recommendation
* Supplied conventional `publicKey` shape and owner binding, not key validity
* Outbox OrderedCollection/OrderedCollectionPage types, counts, links, and embedded activities
* Referenced outbox members being activities rather than pages or Notes
* Pagination parent consistency, cycles, and explicit coverage-limit warnings
* Activity types, actor references, and object references for transitive activities
* HTTP success and ActivityStreams response content types, including profiled JSON-LD
* Response byte limits, request timeouts, and cancellation

Rules draw on [ActivityPub](https://www.w3.org/TR/activitypub/) and
[ActivityStreams collections](https://www.w3.org/TR/activitystreams-core/#collections).
The public-key rule is an interoperability shape check, not an ActivityPub
requirement to publish an RSA key. Recommendations and limits use warnings.

## Boundaries and future tools

Passing checks is not full ActivityPub conformance certification. This release
does not implement JSON-LD expansion, aliased or redefined terms, remote contexts,
signature verification, WebFinger, authenticated fetch, inbox delivery,
Follow/Accept exchanges, authorization checks, or remote mutation. Extension
activity types expressed as absolute HTTP(S) IRIs produce an unchecked-type warning.
Unknown properties are allowed.

Inline activities inherit the enclosing context. Linked activities and linked
collection pages are fetched as standalone documents. Embedded pagination
objects are followed through their id/href; their embedded representation is not
traversed directly. Only the `first`/`next` chain is traversed, not every alternate
page link. Root outboxes with a directly supplied `next` are also supported.

The CLI rejects credential-bearing target URLs and does not follow redirects or
disable TLS validation. HTTP URLs are supported for local development. Use only
trusted targets: advertised outbox, pagination, and activity links may reference
other hosts, including private networks. The injected client's redirect and
network policies apply to SDK consumers. This is a developer tool, not a safe
public URL-scanning service.

The SDK returns data rather than presentation so later test scenarios, assertion
adapters, and a future UI can reuse the same checks.

## Run toolkit tests independently

```powershell
dotnet test .\src\ActivityPub.Testing\ActivityPub.Testing.sln
```

This solution contains only the SDK, CLI, and toolkit tests. Both repository
solutions also include these projects and BadgeFed's integration tests.

## BadgeFed findings

Run real MVC endpoint tests against isolated, migrated SQLite databases:

```powershell
dotnet test .\src\BadgeFed.Tests\BadgeFed.Tests.csproj --filter FullyQualifiedName~ActivityPubEndpointTests
dotnet test .\src\BadgeFed.Tests\BadgeFed.Tests.csproj --filter Category=KnownDefect
```

The fixture uses `TestServer`, actual controllers, MVC serialization, and content
negotiation. It does not boot BadgeFed's production startup, OAuth configuration,
or background workers, and never opens an existing BadgeFed database.

The current tests verify valid actor responses for both ActivityStreams Accept
types, HTML redirects, and an empty outbox. Three known-defect characterization
tests deliberately assert the observed failures rather than pretending BadgeFed
is conformant:

1. A populated actor outbox puts a page URL in `orderedItems` instead of advertising
   it via `first`. Dereferencing it produces `AP-ACTIVITY-TYPE`. For larger
   collections the root also produces `AP-COLLECTION-PAGING`.
2. Pagination emits `max_id`/`min_id`, but action parameters bind `maxId`/`minId`.
   With 21 fingerprinted legacy grants, reading the generated next link repeats
   the first page and then the same next link, producing `AP-PAGING-CYCLE`.
3. Accepted local grants fail while generating their Open Badges 3.0 attachments.
   Database materialization leaves `BadgeRecord.Actor` as an empty actor, while
   the outbox only hydrates a null actor. The credential generator throws
   `InvalidOperationException` for missing issuer signing data. TestServer
   propagates that exception; a normal HTTP host would return an error response.

The first two cases use fingerprinted legacy rows without an acceptance timestamp
to exercise pagination independently of the third defect. BadgeFed's application
implementation has not been changed. When fixing a defect, convert its
characterization test into an assertion of the corrected behavior.
