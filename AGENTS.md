## Architectural principles

- Prefer primitive tool parameters. Flatten nested object properties wherever possible.
- Create separate CRUD tools for nested collections wherever possible.
- Use raw JSON string inputs only when really necessary.
- Support multiple authentication paths and environments where applicable. Tools may expose additional functionality when delegated Microsoft 365 access is available.
- Prefer MCP resources and resource templates for GET operations wherever possible.
- Use structured content with predefined output schemas wherever possible. Verify that external types (e.g. Microsoft Graph models) work correctly with schema generation and serialization. Otherwise, define simple structured output types.
- Always use MCP Elicitation before POST, PUT, PATCH and DELETE operations when the client advertises elicitation support. Execute only after acceptance. Otherwise, execute using the supplied tool arguments and defaults.
- Create rich MCP elicitation forms with dynamically populated enums wherever possible, strictly within the MCP specification.
- Never introduce proprietary MCP extensions or non-standard protocol behavior.