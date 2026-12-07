You are working on Giral, a native GTK4/Libadwaita application framework for C# built on Gir.Core and standard Blueprint.

Repository: https://github.com/XSilverTH/Giral

Your task is a bounded improvement to the existing framework, not a rewrite of the project.

Before implementing, inspect the current implementation, relevant documentation, gallery usage and existing tests. The review findings may refer to an older commit, so verify that the issue still exists.

General requirements:

- Preserve standard Blueprint syntax and the official compiler.
- Preserve native GTK interoperability and NativeAOT compatibility.
- Prefer idiomatic modern C# and compile-time generation.
- Do not require CommunityToolkit.Mvvm unless implementing an explicitly optional integration.
- Treat existing public APIs as experimental and change them when necessary. Backward compatibility is not currently a priority.
- Do not introduce redundant abstractions merely to preserve existing ones.
- Keep Giral general-purpose.
- GirCore.Blueprint and SilverScreen, if available, are requirements and historical references, not architectures to copy.
- The gallery is a real consumer of the framework. Update it to demonstrate the improved API rather than leaving it on the old approach.
- The gallery must not implement workarounds for shortcomings that should be solved by Giral.
- Keep advanced escape hatches available without making them mandatory for ordinary application code.
- Add meaningful regression tests, execute them, and verify relevant GTK and NativeAOT behavior.
- Update documentation to match actual implementation.
- Make small, coherent, verified atomic Git commits throughout the task.
- Do not modify unrelated subsystems or push to a remote.

Be creative when designing the consumer-facing API. The examples in the task are illustrations of desired ergonomics, not mandatory API signatures.

At completion, report what changed, why the design was chosen, before-and-after consumer examples, tests actually executed, remaining limitations and commit hashes.
