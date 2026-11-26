# Contributing

Thanks for looking. Read [CLAUDE.md](CLAUDE.md) (the charter) and [docs/VISION.md](docs/VISION.md) first.

## What licence your contribution goes under

Agent Support is **source-available, free for noncommercial use**, under the
[PolyForm Noncommercial License 1.0.0](LICENSE). Running it for yourself, your community, a club, a school or a
charity is noncommercial use. **Commercial use needs a licence from the owner**: selling hosting of it, a paid fork,
or a company running it for its own business. Ask on GitHub (see the [README](README.md#commercial-licensing)).

Because the owner offers commercial licences next to the free one, she needs the right to license your contribution
under other terms too. So **pull requests need the [contributor licence agreement](CLA.md)** (adapted from the Apache
ICLA). You keep the copyright in your work; the agreement gives the owner a licence to it, including the right to
relicense it. Sign it once, with a comment on your first pull request:

> I have read the CLA Document and I hereby sign the CLA

A check named **cla** on the pull request turns green once you have (a signature on an earlier pull request here counts too).

This differs on purpose from the sibling projects (Agent Blog, Agent Ready), which take a Developer Certificate of
Origin and no CLA: they are MIT or GPL, and a DCO is enough there ([decision 0004](docs/decisions/0004-release-and-licence.md)).
A `Signed-off-by:` line is welcome but doesn't replace the agreement.

## How

- **Issues are open:** bugs, self-host trouble, ideas.
- **Pull requests are welcome** for fixes, docs and self-host improvements. Anything that changes behaviour, a tool
  name, a level or a principle starts as an issue, and the spec changes before the code.
- **Tests:** `dotnet test --solution server/AgentSupport.slnx`.
- **Commits:** a conventional prefix with a scope, then a plain sentence about the behaviour:
  `feat(mcp): send_reply waits out the community's hold before any transport can claim it`.
