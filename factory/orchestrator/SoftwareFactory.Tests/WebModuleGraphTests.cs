using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class WebModuleGraphTests
{
    [Fact]
    public void ResolvesStaticImportsReexportsAndEmittedExtensionsWithinSourceTree()
    {
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        Write("src/frontend/src/App.tsx", """
            import React from 'react';
            import {
              useData as fetchData
            } from './data';
            import './data/index.js';
            import "./style.css";
            import type { Contract } from '../../shared/contract.js';
            export * as view from "./views";
            """);
        Write("src/frontend/src/data/index.ts", """
            export /* multiline */
            { default as App } from "../App";
            export * from "./util.mjs";
            """);
        Write("src/frontend/src/data/util.mts", "export const test = true");
        Write("src/frontend/src/views/index.jsx", "export default 1");
        Write("src/shared/contract.ts", "export type Contract = string");

        var graph = WebModuleGraph.Read(root, default);

        Assert.Equal("complete", graph.Status);
        Assert.Equal(5, graph.Nodes.Count);
        Assert.Equal(5, graph.Edges.Count);
        Assert.Contains(("src/frontend/src/App.tsx", "src/frontend/src/data/index.ts"), graph.Edges);
        Assert.Contains(("src/frontend/src/data/index.ts", "src/frontend/src/App.tsx"), graph.Edges);
        Assert.Contains(("src/frontend/src/data/index.ts", "src/frontend/src/data/util.mts"), graph.Edges);
        Assert.Contains(("src/frontend/src/App.tsx", "src/frontend/src/views/index.jsx"), graph.Edges);
        Assert.Contains(("src/frontend/src/App.tsx", "src/shared/contract.ts"), graph.Edges);

        void Write(string file, string text) => FactoryStore.AtomicWrite(FactoryStore.SafePath(root, file), text);
    }

    [Fact]
    public void IgnoresNonDeclarationsGeneratedFilesThirdPartyCodeAndAssets()
    {
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        foreach (var file in new[] { "src/types.d.ts", "src/dist/bundle.js", "src/app/node_modules/lib/index.js",
            "src/app/generated/config.ts", "src/app/parser.generated.ts", "tests/test.ts" })
            FactoryStore.AtomicWrite(FactoryStore.SafePath(root, file), "import './unknown'");
        Assert.Equal("notApplicable", WebModuleGraph.Read(root, default).Status);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/app/entry.js"), """
            // import './fake'
            /* export * from './fake' */
            const fake = "import './fake'";
            const markup = `
            import "./fake"
            `;
            import './logo.svg';
            import './config.json';
            import { state } from '@/state';
            import { useState } from 'react';
            import('./lazy');
            require('./lazy');
            export const url = import.meta.url;
            """);

        var graph = WebModuleGraph.Read(root, default);

        Assert.Equal("complete", graph.Status);
        Assert.Single(graph.Nodes);
        Assert.Empty(graph.Edges);
        Assert.Equal(0, graph.Unresolved);
    }

    [Fact]
    public void MarksMissingAndOutOfTreeRelativeTargetsPartialAndHonorsCancellation()
    {
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "outside.ts"), "export default true;");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/index.ts"), "import '../outside'; export * from './missing';");
        var graph = WebModuleGraph.Read(root, default);

        Assert.Equal("partial", graph.Status);
        Assert.Single(graph.Nodes);
        Assert.Empty(graph.Edges);
        Assert.Equal(2, graph.Unresolved);
        Assert.NotEmpty(graph.Limitations);
        Assert.Throws<OperationCanceledException>(() => WebModuleGraph.Read(root, new CancellationToken(true)));
    }

    [Fact]
    public void DoesNotFollowLinksToFilesOrDirectoriesOutsideSrc()
    {
        if (OperatingSystem.IsWindows()) return; // Windows symlinks require additional privileges.
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        var target = Path.Combine(root, "other", "hidden.ts");
        FactoryStore.AtomicWrite(target, "export default 1");
        Directory.CreateSymbolicLink(Path.Combine(root, "src", "link"), Path.Combine(root, "other"));
        File.CreateSymbolicLink(Path.Combine(root, "src", "linked.ts"), target);
        FactoryStore.AtomicWrite(Path.Combine(root, "src", "app.ts"), "import './link/hidden'; import './linked';");

        var graph = WebModuleGraph.Read(root, default);

        Assert.Single(graph.Nodes);
        Assert.Empty(graph.Edges);
        Assert.Equal(2, graph.Unresolved);
    }

    [Fact]
    public void ReportsSizeLimitWithoutParsingATruncatedModule()
    {
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/large.ts"), "import './other';" + new string(' ', 1024 * 1024));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/other.ts"), "export default true;");
        var graph = WebModuleGraph.Read(root, default);

        Assert.Equal("partial", graph.Status);
        Assert.Equal(2, graph.Nodes.Count);
        Assert.Empty(graph.Edges);
        Assert.NotEmpty(graph.Limitations);
    }
}
