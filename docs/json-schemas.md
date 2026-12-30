# JSON schemas

The rig and task logic JSON definitions come from the [Python models](api/index.md). The same combined schema is used to generate the Bonsai C# types.

[Download the full schema](schema/aind_physiology_hsfp.json){ .md-button }

??? "View the schema"

    ```json
    --8<-- "schema/aind_physiology_hsfp.json"
    ```

The [Session model](api/session.md) comes from `aind-behavior-services`. Run `uv run hsfp regenerate` from the repository root after changing the local rig or task logic models.
