# Command descriptor schema

[`command-descriptor.schema.json`](command-descriptor.schema.json) is a
[JSON Schema](https://json-schema.org/draft/2020-12/) (draft 2020-12) for the wire form of a
`CommandDescriptor`. It exists so a non-.NET host, plugin, or GUI shell can read and declare
commands without loading this assembly.

## Reading it

`--help --json` writes the standard output envelope. Its `data` member contains the help document:

- `data.command` validates against the schema root;
- `data.inheritedOptions[*]` and `data.globalOptions[*]` validate against `#/$defs/option`, and
  `data.shadowed[*].command` validates against the schema root;
- command metadata (`group`, `order`, `payloadType`, `outputSchema`, `execution`, `effects`) and
  option/argument metadata (`secret`, `effects`) use the same camel-cased shape and schema
  definitions; `outputSchema` is JSON text for the command's structured `data` payload, not the
  output envelope;
- a descriptor received over IPC, or one a host wants to post back, uses the same shape;
- a `CommandCatalogSnapshot` stores its `commands` array and its `application.parser.globalOptions`
  using this same schema, beside its own snapshot format/model version and host metadata.

Any draft-2020-12 validator can load the file; no Respect package is involved. For example:

```sh
acme build --help --json | jq '.data.command' > command.json
check-jsonschema --schemafile command-descriptor.schema.json command.json
```

The canonical serializer is `CommandModelJson`. It writes camel-cased member names, enum values as
their member names, and omits nulls and empty collections, so an absent optional member means the
default documented by the model. Derived members (`hasSubcommands`, `isRequired`) are emitted by
the serializer but ignored on input because they have no setter; the schema marks them
`"readOnly": true`. `metadata` is the only open object; every other object is closed.

## Versioning

The schema is versioned with the command model, not on its own. A change to the serialized model
updates this file in the same release, and additive optional members are the only compatible
change. Consumers should ignore members they do not recognise rather than assume the schema is
complete for a newer version.

## It is not a validator

The schema describes shape: member names, types, required members, enum spellings, and the
identifier and name grammars. It cannot express the model's semantic rules, such as an arity whose
maximum is below its minimum, a flag that declares a non-boolean value type, conflicting option
names, or a required argument after an optional one. Those are enforced at runtime by
`DescriptorValidator` when a descriptor is registered. Treat schema validation as the first pass,
not a replacement for loading the descriptor into the host, which remains the authority.
