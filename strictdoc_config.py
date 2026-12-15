from strictdoc.core.project_config import ProjectConfig


def create_config() -> ProjectConfig:
    config = ProjectConfig(
        project_title="Cameo 1.0 Language & Toolchain Requirements",
        dir_for_sdoc_assets="docs/requirements",
        project_features=[
            "REQUIREMENT_TO_SOURCE_TRACEABILITY",
            "TABLE_SCREEN",
            "TRACEABILITY_SCREEN",
            "DEEP_TRACEABILITY_SCREEN",
        ],
        include_doc_paths=[
            "docs/requirements/**",
        ],
        exclude_doc_paths=[
            "external/**",
            "rust/**/target/**",
            "**/bin/**",
            "**/obj/**",
        ],
        include_source_paths=[
            "benchmarks/templates/**",
            "tools/Cameo.Prelude/*.cs",
            "benchmarks/allocations/*.cs",
            "benchmarks/allocations/README.md",
            "docs/cameo-config.md",
            "docs/cookbook.md",
            "docs/templates.md",
            "editors/vscode/extension.js",
            "embed/cameo_embed/run.sh",
            "examples/lib/**",
            "examples/native-aot/**",
            "examples/config/**",
            "examples/template-host/Program.cs",
            "examples/run.sh",
            "examples/*.cameo",
            "src/**",
            "tests/**",
            "rust/**",
        ],
        exclude_source_paths=[
            "external/**",
            "tests/data/**",
            "rust/**/target/**",
            "**/bin/**",
            "**/obj/**",
        ],
    )
    return config
