# lib-contracts

The message formats that components in different repositories exchange, published as the package
`@example/contracts`.

**Why it is a repository of its own**: condition K3, more than one product uses it.

One version is supported at a time. Every consumer pins an exact version, and within one build of a
product no two components use different versions.
