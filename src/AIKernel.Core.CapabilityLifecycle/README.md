# Managed capability lifecycle

A trusted .NET 11 host can use `ManagedCapabilityHost` through the frozen
`ICapabilityLifecycle` and `ICapabilityModuleInvoker` interfaces. Host administration
accepts a previously verified VFS installation and a read-only snapshot of its
approved declarations and bytes. Registering an invocation request cannot create a mount.

1. As the operator, supply the policy revision, permitted permissions and a function that checks
   the authenticated caller and operation. Attach a `MountedCapabilityPackage`.
2. Register the package's declaration, verify its registration ID and activate its verification ID.
   The ROM is UTF-8 JSON of the shared `CapabilityModuleDescriptor` (default .NET JSON property
   names and numeric enums). Declare a public top-level, parameterless `ICapabilityModuleInvoker`
   with kind `ManagedAssembly` and mode `AssemblyReference`.
3. Invoke through the active host. Verification checks both SHA-256 digests against trusted
   install metadata, matches the ROM to the approved descriptor and reads PE metadata.
   Activation rechecks the immutable snapshot and binds the specified type from those same bytes.
   Invocation constructs an instance per call and disposes it after the call.
4. Deactivate, unregister, then detach the mount. An in-flight call returns `InUse` to
   the operator and closes admission to new calls. Retry deactivation after the admitted call finishes.

The host keeps its lifecycle state in process. On restart the operator supplies trusted
installations and verifies capabilities again. Keep lifecycle administration separate from caller
access. The managed module runs with the host process permissions. Use trusted in-process
assemblies with dependencies already available in the host. Remote, native, CLI and sandbox
invocation modes return `Unsupported`. VFS package installation, repository ordering,
signature policy and package publication are independent operations.

The executable example and its acceptance tests use UTF-8 text hashing and a real managed DLL.
See the [source and Windows build instructions](https://github.com/AIKernel-NET/AIKernel.Core/tree/dev/samples/CapabilityLifecycle).

The same host must own the authoritative mount table and capability host. Serialize activation
and unmount for each mount. Before removing any VFS backing state, call `TryDetach` under that
authority and refuse unmount if it returns false. Keep the installed snapshot available if VFS
removal fails; reattach it before accepting new registrations. Independent, uncoordinated mount
tables cannot enforce this lifetime. The reference uses in-process snapshots only.
