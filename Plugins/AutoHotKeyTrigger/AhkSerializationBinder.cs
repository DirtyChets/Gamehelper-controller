// <copyright file="AhkSerializationBinder.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace AutoHotKeyTrigger
{
    using System;
    using System.Reflection;
    using Newtonsoft.Json.Serialization;

    /// <summary>
    ///     Resolves the "$type" entries of this plugin's own types (e.g. the Wait component)
    ///     directly from this plugin's assembly.
    ///     The plugin is loaded as a collectible assembly, which the default Newtonsoft binder
    ///     can not resolve by name (Assembly.LoadWithPartialName throws
    ///     "Resolving to a collectible assembly is not supported").
    /// </summary>
    public sealed class AhkSerializationBinder : DefaultSerializationBinder
    {
        private static readonly Assembly PluginAssembly = typeof(AhkSerializationBinder).Assembly;
        private static readonly string? PluginAssemblyName = PluginAssembly.GetName().Name;

        /// <inheritdoc />
        public override Type BindToType(string? assemblyName, string typeName)
        {
            if (string.Equals(assemblyName, PluginAssemblyName, StringComparison.Ordinal))
            {
                var type = PluginAssembly.GetType(typeName, throwOnError: false);
                if (type != null)
                {
                    return type;
                }
            }

            return base.BindToType(assemblyName, typeName);
        }
    }
}
