# Razor-Compiler

The Razor syntax provides a fast, terse, clean and lightweight way to combine server code with HTML to create dynamic web content. This repo contains the parser and the C# code generator for the Razor syntax.

## Building from source

To run a complete build on command line only, execute `build.cmd` or `build.sh` without arguments. See [developer documentation](https://github.com/aspnet/Home/wiki) for more details.

## Opt in to reconciliation for manual text input binding

Projects that use `value="@model.Value"` and `@oninput` to implement two-way binding can opt in to the same input reconciliation as `@bind:event="oninput"`. Add the following to the project file when using the Razor source generator:

```xml
<PropertyGroup>
  <RazorEnableManualInputBinding>true</RazorEnableManualInputBinding>
</PropertyGroup>
<ItemGroup>
  <CompilerVisibleProperty Include="RazorEnableManualInputBinding" />
</ItemGroup>
```

Recompile the project after changing this setting. By default nothing changes. The opt-in applies to native `<input>` elements with an explicit `value` expression and `@oninput`, and with no `type` or a literal `type="text"`. It does not apply when an explicit `@bind` or an attribute splat is present.

After opting in, rendering back the exact event value acknowledges the browser edit without rewriting the field, so a delayed render cannot overwrite newer typing with that echo. Rendering a different value still updates the field, for example to normalize or clear it. Enable this setting only when the matching handlers are meant to be bindings: an observer-only handler can cause the unchanged model value to be restored, and an intentional write identical to the event value is treated as an acknowledgment.
