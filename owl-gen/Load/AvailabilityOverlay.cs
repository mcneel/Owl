using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Owl.Gen.Model;

namespace Owl.Gen.Load;

/// <summary>
/// A second library whose public surface is a subset of the documented one, read from its
/// compiled assembly so the documented pages can say which of their types and members it has.
/// </summary>
/// <remarks>
/// Read from the assembly rather than from a project or its doc XML. The assembly is what ships,
/// so the set is exactly what a user of the other library can call; a project would need its
/// checkout and a restore, and the doc XML lists only what carries a doc comment.
/// Matching is by doc id, which two libraries compiled from the same sources share.
/// </remarks>
sealed class AvailabilityOverlay
{
  /// <summary>The name the site shows on its chip and filter, e.g. "rhino3dm".</summary>
  public string Name { get; }

  /// <summary>The assembly the surface was read from.</summary>
  public string AssemblyPath { get; }

  /// <summary>Doc ids of every public or protected type and member in the assembly.</summary>
  public HashSet<string> DocIds { get; } = new(StringComparer.Ordinal);

  AvailabilityOverlay(string name, string assemblyPath)
  {
    Name = name;
    AssemblyPath = assemblyPath;
  }

  /// <summary>Reads a <c>&lt;name&gt;=&lt;assembly.dll&gt;</c> value.</summary>
  /// <exception cref="ArgumentException">The value is not in that form or the file is missing.</exception>
  public static (string Name, string Path) ParseArgument(string value)
  {
    int at = value.IndexOf('=');
    string name = at > 0 ? value[..at].Trim() : "";
    string path = at > 0 ? value[(at + 1)..].Trim() : "";

    if (name.Length == 0 || !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
    {
      throw new ArgumentException($"--available {value}: expected <name>=<assembly.dll>.");
    }

    string full = System.IO.Path.GetFullPath(path);

    if (!File.Exists(full))
    {
      throw new ArgumentException($"--available {value}: {full} not found.");
    }

    return (name, full);
  }

  /// <summary>
  /// Loads the assembly's surface.
  /// </summary>
  /// <param name="name">The overlay's display name.</param>
  /// <param name="assemblyPath">The compiled assembly.</param>
  /// <param name="references">
  /// References to bind its signatures against. A documented project's are right: without the
  /// framework, every System type in a signature is an error type and its doc id comes out wrong.
  /// </param>
  public static AvailabilityOverlay Load(string name, string assemblyPath, IEnumerable<MetadataReference> references)
  {
    var overlay = new AvailabilityOverlay(name, assemblyPath);
    MetadataReference self = MetadataReference.CreateFromFile(assemblyPath);

    var compilation = CSharpCompilation.Create(
      "owl-available-" + name,
      references: references.Append(self));

    if (compilation.GetAssemblyOrModuleSymbol(self) is not IAssemblySymbol assembly)
    {
      throw new InvalidOperationException($"--available {name}: {assemblyPath} is not a .NET assembly.");
    }

    overlay.Walk(assembly.GlobalNamespace);
    return overlay;
  }

  void Walk(INamespaceSymbol ns)
  {
    foreach (INamespaceSymbol child in ns.GetNamespaceMembers())
    {
      Walk(child);
    }

    foreach (INamedTypeSymbol type in ns.GetTypeMembers())
    {
      Walk(type);
    }
  }

  void Walk(INamedTypeSymbol type)
  {
    if (!IsVisible(type))
    {
      return;
    }

    Add(type);

    // A delegate's Invoke, BeginInvoke and constructor are the runtime's, not the library's.
    if (type.TypeKind == TypeKind.Delegate)
    {
      return;
    }

    foreach (ISymbol member in type.GetMembers())
    {
      if (member is INamedTypeSymbol nested)
      {
        Walk(nested);
      }
      // Implicit members - a struct's or enum's default constructor - are compiled into the
      // metadata but never documented, so they could only ever show up as unmatched.
      else if (IsVisible(member) && !member.IsImplicitlyDeclared)
      {
        Add(member);
      }
    }
  }

  void Add(ISymbol symbol)
  {
    if (symbol.GetDocumentationCommentId() is string id)
    {
      DocIds.Add(id);
    }
  }

  static bool IsVisible(ISymbol symbol)
  {
    return symbol.DeclaredAccessibility is
      Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;
  }

  /// <summary>
  /// Marks every documented type and member the overlay has, and returns the overlay's doc ids
  /// that matched nothing documented.
  /// </summary>
  /// <remarks>
  /// The leftovers are worth printing: the overlay is meant to be a subset, so anything it has that
  /// the documented set lacks means the two were built from different sources.
  /// </remarks>
  public List<string> Apply(IEnumerable<ApiAssembly> assemblies)
  {
    var matched = new HashSet<string>(StringComparer.Ordinal);

    foreach (ApiAssembly assembly in assemblies)
    {
      foreach (ApiType type in assembly.Types)
      {
        if (DocIds.Contains(type.DocId))
        {
          (type.AvailableIn ??= []).Add(Name);
          matched.Add(type.DocId);
        }

        foreach (ApiMember member in type.Members)
        {
          if (DocIds.Contains(member.DocId))
          {
            (member.AvailableIn ??= []).Add(Name);
            matched.Add(member.DocId);
          }
        }
      }
    }

    return DocIds
      .Where(id => !matched.Contains(id) && IsDocumentedKind(id))
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToList();
  }

  /// <summary>
  /// Whether owl would have documented a symbol with this id at all. Accessors, event adders and
  /// operators' compiler names are folded into their property or event, so they never match and are
  /// not worth reporting.
  /// </summary>
  static bool IsDocumentedKind(string id)
  {
    // A class without a constructor gets a public parameterless one from the compiler. In metadata
    // it looks declared, so it cannot be told apart from a written one; owl documents neither.
    if (id.EndsWith(".#ctor", StringComparison.Ordinal))
    {
      return false;
    }

    return !(id.Contains(".get_") || id.Contains(".set_") || id.Contains(".add_") || id.Contains(".remove_"));
  }
}
