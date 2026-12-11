# BgpConsole coding guidelines

- Target .NET 10. Use async APIs for I/O and pass cancellation tokens through to the underlying operation. Keep parsing and encoding synchronous.
- Use wire-valued enums for protocol choices (message types, capability codes, AFI/SAFI, flags), not unexplained numeric IDs. Convert at wire boundaries and preserve unknown codes. Lengths, offsets, counts, AS numbers, and timers are quantities, not enums. Keep independent wire-test vectors literal.
- Document new types, fields, properties, constructors, and methods at every accessibility, including private and internal. Put `<summary>`, its text, and `</summary>` on separate `///` lines. Declare one field at a time and leave a blank line between member declarations.
- Use `<param>` for each parameter and `<returns>` for returned values. Explain ownership or cancellation when it matters. Use `<inheritdoc/>` on an override or interface implementation only if the inherited docs cover its full contract.
- Use braces for `if`/`else` and expanded block bodies for methods and lambdas.
- In large modules or multi-step methods, a short comment before a logical block can explain its purpose, an invariant it preserves, or why one phase must precede another. These comments are optional: size alone is not a reason to add one. Leave self-explanatory code uncommented.
- Apply these conventions as code is added or changed; avoid unrelated reformatting. Add focused tests under `tests/` and run `dotnet test -c Release`.
