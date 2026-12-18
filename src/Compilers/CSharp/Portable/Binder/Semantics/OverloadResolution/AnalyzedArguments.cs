// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.PooledObjects;

namespace Microsoft.CodeAnalysis.CSharp
{
    /// <summary>
    /// Instances of this object are pooled.
    /// The expected usage patter is:
    ///     1. Get instance from the pool by using suitable GetIntance* helper of the class.
    ///     2. Fill the instance with information about arguments.
    ///     3. Freeze the instance to prevent further modifications.
    ///     4. Now the instance can be used for binding operations. It is unexpected to do so
    ///        with an instance that is not frozen.
    /// </summary>
    internal sealed class AnalyzedArguments
    {
        private readonly ArrayBuilder<BoundExpression> _arguments;
        private ImmutableArray<BoundExpression> _argumentsAsImmutable;
        private readonly ArrayBuilder<(string Name, Location Location)?> _names;
        private readonly ArrayBuilder<RefKind> _refKinds;
        private bool _includesReceiverAsArgument;
        private ThreeState _lazyHasDynamicArgument;
        private bool _frozen;

        internal AnalyzedArguments()
        {
            this._arguments = new ArrayBuilder<BoundExpression>(32);
            this._names = new ArrayBuilder<(string, Location)?>(32);
            this._refKinds = new ArrayBuilder<RefKind>(32);
        }

        public ArgumentsInfo<BoundExpression> Arguments => new ArgumentsInfo<BoundExpression>(_arguments);
        public ArgumentsInfo<(string Name, Location Location)?> Names => new ArgumentsInfo<(string Name, Location Location)?>(_names);
        public ArgumentsInfo<RefKind> RefKinds => new ArgumentsInfo<RefKind>(_refKinds);
        public bool IncludesReceiverAsArgument => _includesReceiverAsArgument;

        public void Clear()
        {
            this._arguments.Clear();
            this._argumentsAsImmutable = default;
            this._names.Clear();
            this._refKinds.Clear();
            this._includesReceiverAsArgument = false;
            this._frozen = false;
            _lazyHasDynamicArgument = ThreeState.Unknown;
        }

        public void Freeze()
        {
            Debug.Assert(!_frozen);
            _frozen = true;
        }

        public bool IsFrozen => _frozen;

        public ImmutableArray<BoundExpression> ArgumentsToImmutable()
        {
            if (!_frozen)
            {
                throw ExceptionUtilities.Unreachable();
            }

            if (_argumentsAsImmutable.IsDefault)
            {
                _argumentsAsImmutable = _arguments.ToImmutable();
            }

            return _argumentsAsImmutable;
        }

        public BoundExpression Argument(int i)
        {
            return _arguments[i];
        }

        public void Add(IdentifierNameSyntax? name, RefKind refKind, BoundExpression argument)
        {
            if (_frozen)
            {
                throw ExceptionUtilities.Unreachable();
            }

            bool hasRefKinds = _refKinds.Any();
            if (refKind != CodeAnalysis.RefKind.None)
            {
                // The common case is no ref or out arguments. So we defer all work until the first one is seen.
                if (!hasRefKinds)
                {
                    hasRefKinds = true;

                    int argCount = _arguments.Count;
                    for (int i = 0; i < argCount; ++i)
                    {
                        _refKinds.Add(CodeAnalysis.RefKind.None);
                    }
                }
            }

            if (hasRefKinds)
            {
                _refKinds.Add(refKind);
            }

            bool hasNames = _names.Any();
            if (name != null)
            {
                // The common case is no named arguments. So we defer all work until the first named argument is seen.
                if (!hasNames)
                {
                    int argCount = _arguments.Count;
                    for (int i = 0; i < argCount; ++i)
                    {
                        _names.Add(null);
                    }
                }

                _names.Add((name.Identifier.ValueText, name.Location));
            }
            else if (hasNames)
            {
                _names.Add(null);
            }

            _arguments.Add(argument);
        }

        public void AddExtensionMethodReceiverArgument(RefKind refKind, BoundExpression receiver)
        {
            Debug.Assert(_arguments.Count == 0);
            Debug.Assert(_names.Count == 0);
            Debug.Assert(_refKinds.Count == 0);

            if (_frozen)
            {
                throw ExceptionUtilities.Unreachable();
            }

            if (refKind != CodeAnalysis.RefKind.None)
            {
                _refKinds.Add(refKind);
            }

            _includesReceiverAsArgument = true;
            _arguments.Add(receiver);
        }

        /// <summary>
        /// Combine the receiver and arguments of an extension method
        /// invocation into a single argument list to allow overload resolution
        /// to treat the invocation as a static method invocation with no receiver.
        /// </summary>
        public static AnalyzedArguments GetInstanceWithExtensionReceiverAndFreeze(BoundExpression receiver, AnalyzedArguments? originalArguments)
        {
            Debug.Assert(receiver != null);

            var instance = GetInstance();

            instance._includesReceiverAsArgument = true;
            ArrayBuilder<BoundExpression> arguments = instance._arguments;
            arguments.Add(receiver);

            if (originalArguments is not null)
            {
                arguments.AddRange(originalArguments._arguments);
            }

            if (originalArguments?._names.Count > 0)
            {
                ArrayBuilder<(string Name, Location Location)?> names = instance._names;
                names.Add(null);
                names.AddRange(originalArguments._names);
            }

            if (originalArguments?._refKinds.Count > 0)
            {
                ArrayBuilder<RefKind> refKinds = instance._refKinds;
                refKinds.Add(CodeAnalysis.RefKind.None);
                refKinds.AddRange(originalArguments._refKinds);
            }

            instance.Freeze();
            return instance;
        }

        public static AnalyzedArguments GetInstanceAndFreeze(ArrayBuilder<BoundExpression> arguments, ArrayBuilder<RefKind> refKinds)
        {
            Debug.Assert(refKinds.Count == 0 || refKinds.Count == arguments.Count);

            var instance = GetInstance();

            instance._arguments.AddRange(arguments);
            instance._refKinds.AddRange(refKinds);

            instance.Freeze();
            return instance;
        }

        public static AnalyzedArguments GetInstanceAndFreeze(ImmutableArray<BoundExpression> args, ImmutableArray<(string Name, Location Location)?> names)
        {
            Debug.Assert(names.IsDefaultOrEmpty || names.Length == args.Length);

            var instance = GetInstance();

            instance._arguments.AddRange(args);
            instance._argumentsAsImmutable = args;

            if (!names.IsDefault)
            {
                instance._names.AddRange(names);
            }

            instance.Freeze();
            return instance;
        }

        public string? Name(int i)
        {
            if (_names.Count == 0)
            {
                return null;
            }

            var nameAndLocation = _names[i];
            return nameAndLocation?.Name;
        }

        public ImmutableArray<string?> GetNames()
        {
            int count = this._names.Count;

            if (count == 0)
            {
                return default;
            }

            var builder = ArrayBuilder<string?>.GetInstance(this._names.Count);
            AddNames(builder);
            return builder.ToImmutableAndFree();
        }

        private void AddNames(ArrayBuilder<string?> builder)
        {
            for (int i = 0; i < this._names.Count; ++i)
            {
                builder.Add(_names[i]?.Name);
            }
        }

        public ArrayBuilder<BoundExpression> GetArgumentsArrayBuilderInstance(int? capacity = null)
        {
            var argsBuilder = ArrayBuilder<BoundExpression>.GetInstance(GetDestinationBuilderCapacity(_arguments, capacity));
            argsBuilder.AddRange(_arguments);
            return argsBuilder;
        }

        private static int GetDestinationBuilderCapacity<T>(ArrayBuilder<T> source, int? capacity)
        {
            int result = capacity.GetValueOrDefault();
            if (result == 0)
            {
                return source.Count;
            }

            return Math.Max(result, source.Count);
        }

        public ArrayBuilder<string?>? GetNamesArrayBuilderInstanceOrNull(int? capacity = null)
        {
            if (_names.Count == 0)
            {
                return null;
            }

            var namesBuilder = ArrayBuilder<string?>.GetInstance(GetDestinationBuilderCapacity(_names, capacity));
            AddNames(namesBuilder);
            return namesBuilder;
        }

        public ArrayBuilder<RefKind>? GetRefKindsArrayBuilderInstanceOrNull(int? capacity = null)
        {
            if (_refKinds.Count == 0)
            {
                return null;
            }

            var refKindsBuilder = ArrayBuilder<RefKind>.GetInstance(GetDestinationBuilderCapacity(_refKinds, capacity));
            refKindsBuilder.AddRange(_refKinds);
            return refKindsBuilder;
        }

        public RefKind RefKind(int i)
        {
            return _refKinds.Count > 0 ? _refKinds[i] : Microsoft.CodeAnalysis.RefKind.None;
        }

        public bool IsExtensionMethodReceiverArgument(int i)
        {
            return (i == 0) && this.IncludesReceiverAsArgument;
        }

        public bool HasDynamicArgument
        {
            get
            {
                if (_lazyHasDynamicArgument.HasValue())
                {
                    return _lazyHasDynamicArgument.Value();
                }

                bool hasRefKinds = _refKinds.Count > 0;
                for (int i = 0; i < _arguments.Count; i++)
                {
                    var argument = _arguments[i];

                    // By-ref dynamic arguments don't make the invocation dynamic.
                    if ((object?)argument.Type != null && argument.Type.IsDynamic() && (!hasRefKinds || _refKinds[i] == Microsoft.CodeAnalysis.RefKind.None))
                    {
                        _lazyHasDynamicArgument = ThreeState.True;
                        return true;
                    }
                }

                _lazyHasDynamicArgument = ThreeState.False;
                return false;
            }
        }

        public bool HasErrors
        {
            get
            {
                foreach (var argument in this._arguments)
                {
                    if (argument.HasAnyErrors)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        #region "Poolable"

        public static AnalyzedArguments GetInstance()
        {
            return Pool.Allocate();
        }

        public static AnalyzedArguments GetInstanceAndFreeze()
        {
            var instance = GetInstance();
            instance.Freeze();
            return instance;
        }

        public static AnalyzedArguments GetInstanceAndFreeze(AnalyzedArguments original)
        {
            var instance = GetInstance();
            instance._arguments.AddRange(original._arguments);
            instance._argumentsAsImmutable = original._argumentsAsImmutable;
            instance._names.AddRange(original._names);
            instance._refKinds.AddRange(original._refKinds);
            instance._includesReceiverAsArgument = original._includesReceiverAsArgument;
            instance._lazyHasDynamicArgument = original._lazyHasDynamicArgument;
            instance.Freeze();
            return instance;
        }

        public static AnalyzedArguments GetInstanceAndFreeze(
            ImmutableArray<BoundExpression> arguments,
            ImmutableArray<RefKind> argumentRefKindsOpt,
            ImmutableArray<(string, Location)?> argumentNamesOpt)
        {
            var instance = GetInstance();
            instance._arguments.AddRange(arguments);
            if (!argumentRefKindsOpt.IsDefault)
            {
                instance._refKinds.AddRange(argumentRefKindsOpt);
            }

            if (!argumentNamesOpt.IsDefault)
            {
                instance._names.AddRange(argumentNamesOpt);
            }

            instance.Freeze();
            return instance;
        }

        public void Free()
        {
            this.Clear();
            Pool.Free(this);
        }

        //2) Expose the pool or the way to create a pool or the way to get an instance.
        //       for now we will expose both and figure which way works better
        public static readonly ObjectPool<AnalyzedArguments> Pool = CreatePool();

        private static ObjectPool<AnalyzedArguments> CreatePool()
        {
            ObjectPool<AnalyzedArguments>? pool = null;
            pool = new ObjectPool<AnalyzedArguments>(() => new AnalyzedArguments(), 10);
            return pool;
        }

        #endregion
    }

    internal readonly struct ArgumentsInfo<T>
    {
        private readonly ArrayBuilder<T> _builder;
        public ArgumentsInfo(ArrayBuilder<T> builder)
        {
            Debug.Assert(builder is not null);
            _builder = builder;
        }
        public int Count => _builder.Count;
        public T this[int index] => _builder[index];
        public ArrayBuilder<T>.Enumerator GetEnumerator()
        {
            return _builder.GetEnumerator();
        }

        public bool All(Func<T, bool> predicate)
        {
            return _builder.All(predicate);
        }

        public bool IsEmpty => _builder.IsEmpty;

        public bool Any()
        {
            return _builder.Any();
        }

        public T Last()
        {
            return _builder.Last();
        }

        public ImmutableArray<T> ToImmutableOrNull()
        {
            return _builder.ToImmutableOrNull();
        }

        public ImmutableArray<TResult> SelectAsArray<TArg, TResult>(Func<T, TArg, TResult> map, TArg arg)
        {
            return _builder.SelectAsArray(map, arg);
        }

        public ArgumentsInfo<T>? AsNotEmptyOrNull()
        {
            if (IsEmpty)
            {
                return null;
            }

            return this;
        }

        public static implicit operator ArgumentsInfo<T>?(ArrayBuilder<T>? builder)
        {
            if (builder is null)
            {
                return null;
            }

            return new ArgumentsInfo<T>(builder);
        }
    }
}
