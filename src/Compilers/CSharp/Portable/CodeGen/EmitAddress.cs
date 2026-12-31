// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable disable

using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis.CodeGen;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.CSharp.CodeGen
{
    internal partial class CodeGenerator
    {
        /// <summary>
        /// Emits address as in &amp; 
        /// 
        /// May introduce a temp which it will return. (otherwise returns null)
        /// </summary>
        private LocalDefinition EmitAddress(BoundExpression expression, AddressKind addressKind, bool used)
        {
            switch (expression.Kind)
            {
                case BoundKind.RefValueOperator:
                    EmitRefValueAddress((BoundRefValueOperator)expression);
                    EmitPopIfUnused(used);
                    break;

                case BoundKind.Local:
                    return EmitLocalAddress((BoundLocal)expression, addressKind, used);

                case BoundKind.Dup:
                    Debug.Assert(((BoundDup)expression).RefKind != RefKind.None, "taking address of a stack value?");
                    return EmitDupAddress((BoundDup)expression, addressKind, used);

                case BoundKind.ConditionalReceiver:
                    // do nothing receiver ref must be already pushed
                    Debug.Assert(!expression.Type.IsReferenceType);
                    Debug.Assert(!expression.Type.IsValueType || expression.Type.IsNullableType());
                    Debug.Assert(used);
                    EmitPopIfUnused(used);
                    break;

                case BoundKind.ComplexConditionalReceiver:
                    EmitComplexConditionalReceiverAddress((BoundComplexConditionalReceiver)expression, addressKind, used);
                    break;

                case BoundKind.Parameter:
                    return EmitParameterAddress((BoundParameter)expression, addressKind, used);

                case BoundKind.FieldAccess:
                    return EmitFieldAddress((BoundFieldAccess)expression, addressKind, used);

                case BoundKind.ArrayAccess:
                    if (!HasHome(expression, addressKind))
                    {
                        goto default;
                    }

                    EmitArrayElementAddress((BoundArrayAccess)expression, addressKind, used);
                    break;

                case BoundKind.ThisReference:
                    Debug.Assert(expression.Type.IsValueType || IsAnyReadOnly(addressKind), "'this' is readonly in classes");

                    if (used)
                    {
                        if (expression.Type.IsValueType)
                        {

                            if (!HasHome(expression, addressKind))
                            {
                                // a readonly method is calling a non-readonly method, therefore we need to copy 'this'
                                goto default;
                            }

                            _builder.EmitLoadArgumentOpcode(0);
                        }
                        else
                        {
                            _builder.EmitLoadArgumentAddrOpcode(0);
                        }
                    }

                    break;

                case BoundKind.PreviousSubmissionReference:
                    // script references are lowered to a this reference and a field access
                    throw ExceptionUtilities.UnexpectedValue(expression.Kind);

                case BoundKind.BaseReference:
                    Debug.Assert(false, "base is always a reference type, why one may need a reference to it?");
                    break;

                case BoundKind.PassByCopy:
                    return EmitPassByCopyAddress((BoundPassByCopy)expression, addressKind, used);

                case BoundKind.Sequence:
                    return EmitSequenceAddress((BoundSequence)expression, addressKind, used);

                case BoundKind.PointerIndirectionOperator:
                    // The address of a dereferenced address is that address.
                    BoundExpression operand = ((BoundPointerIndirectionOperator)expression).Operand;
                    Debug.Assert(operand.Type.IsPointerType());
                    EmitExpression(operand, used: used);
                    break;

                case BoundKind.PseudoVariable:
                    EmitPseudoVariableAddress((BoundPseudoVariable)expression, used);
                    break;

                case BoundKind.Call:
                    var call = (BoundCall)expression;

                    if (UseCallResultAsAddress(call, addressKind))
                    {
                        EmitCallExpression(call, UseKind.UsedAsAddress);
                        EmitPopIfUnused(used);
                        break;
                    }

                    goto default;

                case BoundKind.FunctionPointerInvocation:
                    var funcPtrInvocation = (BoundFunctionPointerInvocation)expression;
                    var funcPtrRefKind = funcPtrInvocation.FunctionPointer.Signature.RefKind;
                    if (funcPtrRefKind == RefKind.Ref ||
                        (IsAnyReadOnly(addressKind) && funcPtrRefKind == RefKind.RefReadOnly))
                    {
                        EmitCalli(funcPtrInvocation, UseKind.UsedAsAddress);
                        EmitPopIfUnused(used);
                        break;
                    }

                    goto default;

                case BoundKind.DefaultExpression:
                    Debug.Assert(used);
                    var type = expression.Type;

                    var temp = this.AllocateTemp(type, expression.Syntax);
                    _builder.EmitLocalAddress(temp);                  //  ldloca temp
                    _builder.EmitOpCode(ILOpCode.Dup);                //  dup
                    _builder.EmitOpCode(ILOpCode.Initobj);            //  initobj  <type>
                    EmitSymbolToken(type, expression.Syntax);

                    EmitPopIfUnused(used);
                    return temp;

                case BoundKind.ConditionalOperator:
                    if (!HasHome(expression, addressKind))
                    {
                        goto default;
                    }

                    EmitConditionalOperatorAddress((BoundConditionalOperator)expression, addressKind, used);
                    break;

                case BoundKind.AssignmentOperator:
                    var assignment = (BoundAssignmentOperator)expression;
                    if (!assignment.IsRef || !HasHome(assignment, addressKind))
                    {
                        goto default;
                    }
                    else
                    {
                        EmitAssignmentExpression(assignment, used ? UseKind.UsedAsAddress : UseKind.Unused);
                        break;
                    }

                case BoundKind.RefAccess:
                    var right = (BoundRefAccess)expression;
                    Debug.Assert(HasHome(right, addressKind));
                    EmitRefAssignmentValue(right.RefKind, right.Expression, used);
                    break;

                case BoundKind.ThrowExpression:
                    // emit value or address is the same here.
                    Debug.Assert(used);
                    EmitExpression(expression, used);
                    return null;

                default:
                    Debug.Assert(!HasHome(expression, addressKind));
                    return EmitAddressOfTempClone(expression, used);
            }

            return null;
        }

        private static bool UseCallResultAsAddress(BoundCall call, AddressKind addressKind)
        {
            var methodRefKind = call.Method.RefKind;
            return methodRefKind == RefKind.Ref ||
                   (IsAnyReadOnly(addressKind) && methodRefKind == RefKind.RefReadOnly);
        }

        private LocalDefinition EmitPassByCopyAddress(BoundPassByCopy passByCopyExpr, AddressKind addressKind, bool used)
        {
            // Normally we can just defer PassByCopy to the `default`,
            // but in some cases the value inside is already a temp that is local to that node.
            // In such case we can skip extra store/reload
            if (passByCopyExpr.Expression is BoundSequence sequence)
            {
                if (DigForValueLocal(sequence, sequence.Value) != null)
                {
                    return EmitSequenceAddress(sequence, addressKind, used);
                }
            }

            return EmitAddressOfTempClone(passByCopyExpr, used);
        }

        /// <summary>
        /// Emit code for a conditional (aka ternary) operator.
        /// </summary>
        /// <remarks>
        /// (b ? x : y) becomes
        ///     push b
        ///     if pop then goto CONSEQUENCE
        ///     push y
        ///     goto DONE
        ///   CONSEQUENCE:
        ///     push x
        ///   DONE:
        /// </remarks>
        private void EmitConditionalOperatorAddress(BoundConditionalOperator expr, AddressKind addressKind, bool used)
        {
            Debug.Assert(expr.ConstantValueOpt == null, "Constant value should have been emitted directly");

            object consequenceLabel = new object();
            object doneLabel = new object();

            EmitCondBranch(expr.Condition, ref consequenceLabel, sense: true);
            AddExpressionTemp(EmitAddress(expr.Alternative, addressKind, used));

            _builder.EmitBranch(ILOpCode.Br, doneLabel);

            if (used)
            {
                // If we get to consequenceLabel, we should not have Alternative on stack, adjust for that.
                _builder.AdjustStack(-1);
            }

            _builder.MarkLabel(consequenceLabel);
            AddExpressionTemp(EmitAddress(expr.Consequence, addressKind, used));

            _builder.MarkLabel(doneLabel);
        }

        private void EmitComplexConditionalReceiverAddress(BoundComplexConditionalReceiver expression, AddressKind addressKind, bool used)
        {
            Debug.Assert(!expression.Type.IsReferenceType);
            Debug.Assert(!expression.Type.IsValueType);
            Debug.Assert(used);

            var receiverType = expression.Type;

            var whenValueTypeLabel = new Object();
            var doneLabel = new Object();

            EmitInitObj(receiverType, true, expression.Syntax);
            EmitBox(receiverType, expression.Syntax);
            _builder.EmitBranch(ILOpCode.Brtrue, whenValueTypeLabel);

            var receiverTemp = EmitAddress(expression.ReferenceTypeReceiver, addressKind, used: true);
            Debug.Assert(receiverTemp == null);
            _builder.EmitBranch(ILOpCode.Br, doneLabel);
            _builder.AdjustStack(-1);

            _builder.MarkLabel(whenValueTypeLabel);
            // we will not write through this receiver, but it could be a target of mutating calls
            EmitAddress(expression.ValueTypeReceiver, addressKind, used: true);

            _builder.MarkLabel(doneLabel);

            EmitPopIfUnused(used);
        }

        /// <summary>
        /// May introduce a temp which it will return. (otherwise returns null)
        /// </summary>
        private LocalDefinition EmitLocalAddress(BoundLocal localAccess, AddressKind addressKind, bool used)
        {
            var local = localAccess.LocalSymbol;

            if (!HasHome(localAccess, addressKind))
            {
                return EmitAddressOfTempClone(localAccess, used);
            }

            if (IsStackLocal(local))
            {
                if (local.RefKind != RefKind.None)
                {
                    // do nothing, ref should be on the stack
                    EmitPopIfUnused(used);
                }
                else
                {
                    // cannot get address of a stack value. 
                    // Something is wrong with optimizer
                    throw ExceptionUtilities.UnexpectedValue(local.RefKind);
                }
            }
            else if (used)
            {
                _builder.EmitLocalAddress(GetLocal(localAccess));
            }

            return null;
        }

        /// <summary>
        /// May introduce a temp which it will return. (otherwise returns null)
        /// </summary>
        private LocalDefinition EmitDupAddress(BoundDup dup, AddressKind addressKind, bool used)
        {
            if (!HasHome(dup, addressKind))
            {
                return EmitAddressOfTempClone(dup, used);
            }

            if (used)
            {
                if (!dup.IsAlive)
                {
                    throw ExceptionUtilities.Unreachable();
                }

                _builder.EmitOpCode(ILOpCode.Dup);
            }

            return null;
        }

        private void EmitPseudoVariableAddress(BoundPseudoVariable expression, bool used)
        {
            Debug.Assert(used);
            EmitExpression(expression.EmitExpressions.GetAddress(expression), used: used);
        }

        private void EmitRefValueAddress(BoundRefValueOperator refValue)
        {
            // push typed reference
            // refanyval type -- pops typed reference, pushes address of variable
            EmitExpression(refValue.Operand, true);
            _builder.EmitOpCode(ILOpCode.Refanyval);
            EmitSymbolToken(refValue.Type, refValue.Syntax);
        }

        /// <summary>
        /// Emits address of a temp.
        /// Used in cases where taking address directly is not possible 
        /// (typically because expression does not have a home)
        /// 
        /// Introduce a temp which it will return.
        /// </summary>
        private LocalDefinition EmitAddressOfTempClone(BoundExpression expression, bool used)
        {
            EmitExpression(expression, used);

            if (used)
            {
                var value = this.AllocateTemp(expression.Type, expression.Syntax);
                _builder.EmitLocalStore(value);
                _builder.EmitLocalAddress(value);

                return value;
            }

            return null;
        }

        /// <summary>
        /// May introduce a temp which it will return. (otherwise returns null)
        /// </summary>
        private LocalDefinition EmitSequenceAddress(BoundSequence sequence, AddressKind addressKind, bool used)
        {
            DefineAndRecordLocals(sequence);
            EmitSideEffects(sequence);
            var result = EmitAddress(sequence.Value, addressKind, used);
            CloseScopeAndKeepLocals(sequence);

            return result;
        }

        private static LocalSymbol DigForValueLocal(BoundSequence topSequence, BoundExpression value)
        {
            switch (value.Kind)
            {
                case BoundKind.Local:
                    var local = (BoundLocal)value;
                    var symbol = local.LocalSymbol;
                    Debug.Assert(symbol.RefKind == RefKind.None, "No test coverage for the scenario.");
                    if (symbol.RefKind == RefKind.None && topSequence.Locals.Contains(symbol))
                    {
                        return symbol;
                    }
                    break;

                case BoundKind.Sequence:
                    return DigForValueLocal(topSequence, ((BoundSequence)value).Value);

                case BoundKind.FieldAccess:
                    var fieldAccess = (BoundFieldAccess)value;
                    if (!fieldAccess.FieldSymbol.IsStatic)
                    {
                        var receiver = fieldAccess.ReceiverOpt;
                        if (!receiver.Type.IsReferenceType)
                        {
                            return DigForValueLocal(topSequence, receiver);
                        }
                    }
                    break;
            }

            return null;
        }

        private void EmitArrayIndices(ImmutableArray<BoundExpression> indices, bool isSZArray)
        {
            for (int i = 0; i < indices.Length; ++i)
            {
                BoundExpression index = indices[i];
                EmitExpression(index, used: true);
                Microsoft.Cci.PrimitiveTypeCode tc = index.Type.PrimitiveTypeCode;

                // The accessors of multi-dimensional arrays take int32 indices, so a native int would be silently truncated on 64-bit platforms.
                if (isSZArray)
                {
                    TreatLongsAsNative(tc);
                }
                else if (tc == Microsoft.Cci.PrimitiveTypeCode.Int64)
                {
                    _builder.EmitOpCode(ILOpCode.Conv_ovf_i4);
                }
                else if (tc == Microsoft.Cci.PrimitiveTypeCode.UInt64)
                {
                    _builder.EmitOpCode(ILOpCode.Conv_ovf_i4_un);
                }
            }
        }

        private void EmitArrayElementAddress(BoundArrayAccess arrayAccess, AddressKind addressKind, bool used)
        {
            if (!used && !arrayAccess.Type.IsTypeParameter() &&
                (LocalRewriter.IsInvariantArray(arrayAccess.Expression.Type) || IsAnyReadOnly(addressKind)))
            {
                // Side-effects of loading an element value should be the same as side-effects of loading an element reference,
                // but IL is smaller, and might be faster.
                EmitArrayElementLoad(arrayAccess, used: false);
                return;
            }

            EmitExpression(arrayAccess.Expression, used: true);
            EmitArrayIndices(arrayAccess.Indices, ((ArrayTypeSymbol)arrayAccess.Expression.Type).IsSZArray);

            if (ShouldEmitReadOnlyPrefix(arrayAccess, addressKind))
            {
                _builder.EmitOpCode(ILOpCode.Readonly);
            }

            if (((ArrayTypeSymbol)arrayAccess.Expression.Type).IsSZArray)
            {
                _builder.EmitOpCode(ILOpCode.Ldelema);
                var elementType = arrayAccess.Type;
                EmitSymbolToken(elementType, arrayAccess.Syntax);
            }
            else
            {
                _builder.EmitArrayElementAddress(_module.Translate((ArrayTypeSymbol)arrayAccess.Expression.Type),
                                                arrayAccess.Syntax);
            }

            EmitPopIfUnused(used);
        }

        private bool ShouldEmitReadOnlyPrefix(BoundArrayAccess arrayAccess, AddressKind addressKind)
        {
            if (addressKind == AddressKind.Constrained)
            {
                Debug.Assert(arrayAccess.Type.TypeKind == TypeKind.TypeParameter, "constrained call should only be used with type parameter types");
                return true;
            }

            if (!IsAnyReadOnly(addressKind))
            {
                return false;
            }

            // no benefits to value types
            return !arrayAccess.Type.IsValueType;
        }

        /// <summary>
        /// May introduce a temp which it will return. (otherwise returns null)
        /// </summary>
        private LocalDefinition EmitFieldAddress(BoundFieldAccess fieldAccess, AddressKind addressKind, bool used)
        {
            FieldSymbol field = fieldAccess.FieldSymbol;

            if (!HasHome(fieldAccess, addressKind))
            {
                // accessing a field that is not writable (const or readonly)
                return EmitAddressOfTempClone(fieldAccess, used);
            }
            else if (fieldAccess.FieldSymbol.IsStatic)
            {
                EmitStaticFieldAddress(field, fieldAccess.Syntax, used);
                return null;
            }
            else
            {
                return EmitInstanceFieldAddress(fieldAccess, addressKind, used);
            }
        }

        private void EmitStaticFieldAddress(FieldSymbol field, SyntaxNode syntaxNode, bool used)
        {
            _builder.EmitOpCode(ILOpCode.Ldsflda);
            EmitSymbolToken(field, syntaxNode);
            EmitPopIfUnused(used);
        }

        /// <summary>
        /// Checks if expression directly or indirectly represents a value with its own home. In
        /// such cases it is possible to get a reference without loading into a temporary.
        /// </summary>
        private bool HasHome(BoundExpression expression, AddressKind addressKind)
            => HasHome(expression, addressKind, _method, IsPeVerifyCompatEnabled(), _stackLocals);

        private LocalDefinition EmitParameterAddress(BoundParameter parameter, AddressKind addressKind, bool used)
        {
            ParameterSymbol parameterSymbol = parameter.ParameterSymbol;

            if (!HasHome(parameter, addressKind))
            {
                // accessing a parameter that is not writable
                return EmitAddressOfTempClone(parameter, used);
            }

            if (used)
            {
                int slot = ParameterSlot(parameter);
                if (parameterSymbol.RefKind == RefKind.None)
                {
                    _builder.EmitLoadArgumentAddrOpcode(slot);
                }
                else
                {
                    _builder.EmitLoadArgumentOpcode(slot);
                }
            }

            return null;
        }

        /// <summary>
        /// Emits receiver in a form that allows member accesses ( O or &amp; ). 
        /// For verifier-reference types it is the actual reference. 
        /// For the value types it is an address of the receiver.
        /// For generic types it is either a boxed receiver or the address of the receiver with readonly intent. 
        /// 
        /// addressKind - kind of address that is needed in case if receiver is not a reference type.
        /// 
        /// May introduce a temp which it will return. (otherwise returns null)
        /// </summary>
        private LocalDefinition EmitReceiverRef(BoundExpression receiver, AddressKind addressKind, bool used)
        {
            var receiverType = receiver.Type;
            if (receiverType.IsVerifierReference())
            {
                EmitExpression(receiver, used);
                return null;
            }

            if (BoxNonVerifierReferenceReceiver(receiverType, addressKind))
            {
                //[Note: Constraints on a generic parameter only restrict the types that 
                //the generic parameter may be instantiated with. Verification (see Partition III) 
                //requires that a field, property or method that a generic parameter is known 
                //to provide through meeting a constraint, cannot be directly accessed/called 
                //via the generic parameter unless it is first boxed (see Partition III) or 
                //the callvirt instruction is prefixed with the constrained. prefix instruction 
                //(see Partition III). end note]
                EmitExpression(receiver, used);
                // conditional receivers are already boxed if needed when pushed
                if (used && receiver.Kind != BoundKind.ConditionalReceiver)
                {
                    EmitBox(receiver.Type, receiver.Syntax);
                }

                return null;
            }

            Debug.Assert(receiverType.TypeKind == TypeKind.TypeParameter || receiverType.IsValueType);
            return EmitAddress(receiver, addressKind, used);
        }

        private static bool BoxNonVerifierReferenceReceiver(TypeSymbol receiverType, AddressKind addressKind)
        {
            Debug.Assert(!receiverType.IsVerifierReference());
            return receiverType.TypeKind == TypeKind.TypeParameter && addressKind != AddressKind.Constrained;
        }

        /// <summary>
        /// May introduce a temp which it will return. (otherwise returns null)
        /// </summary>
        private LocalDefinition EmitInstanceFieldAddress(BoundFieldAccess fieldAccess, AddressKind addressKind, bool used)
        {
            var field = fieldAccess.FieldSymbol;

            // NOTE: We are not propagating AddressKind.Constrained here.
            // The reason is that while Constrained permits calls, it does not permit 
            // taking field addresses, so we have to turn Constrained into writeable.
            // For ref fields, we only require a readonly address for the receiver
            // since we are loading the field value.
            AddressKind receiverAddressKind = field.RefKind == RefKind.None ?
                    (addressKind == AddressKind.Constrained ? AddressKind.Writeable : addressKind) :
                    (addressKind != AddressKind.ReadOnlyStrict ? AddressKind.ReadOnly : addressKind);

            BoundExpression receiver = fieldAccess.ReceiverOpt;
            if (!used && receiver.Type.IsValueType)
            {
                if (receiver is BoundThisReference && receiver.Type.IsDisplayClassType())
                {
                    // Receiver cannot be a null ref
                    return null;
                }

                if (!IsRef(receiver) && receiver is not BoundPointerIndirectionOperator)
                {
                    // It is enough to get side-effects of getting the receiver
                    return EmitReceiverRef(
                        receiver,
                        receiverAddressKind,
                        used: false);
                }
            }

            var tempOpt = EmitReceiverRef(
                receiver,
                receiverAddressKind,
                used: true);

            _builder.EmitOpCode(field.RefKind == RefKind.None ? ILOpCode.Ldflda : ILOpCode.Ldfld);
            EmitSymbolToken(field, fieldAccess.Syntax);

            // When loading an address of a fixed field, we actually 
            // want to load the address of its "FixedElementField" instead.
            // Both the buffer backing struct and its only field should be at the same location,
            // so we could in theory just use address of the struct, but in some contexts that causes 
            // PEVerify errors because the struct has unexpected type. (Ex: struct& when int& is expected)
            if (field.IsFixedSizeBuffer)
            {
                var fixedImpl = field.FixedImplementationType(_module);
                var fixedElementField = fixedImpl.FixedElementField;

                // if we get a mildly corrupted FixedImplementationType which does
                // not happen to have fixedElementField
                // we just leave address of the whole struct.
                //
                // That seems an adequate fallback because:
                // 1) it should happen only in impossibly rare cases involving malformed types
                // 2) the address of the struct is same as that of the buffer, just type is wrong.
                //    and that only matters to the verifier and we are in unsafe context anyways.
                if ((object)fixedElementField != null)
                {
                    _builder.EmitOpCode(ILOpCode.Ldflda);
                    EmitSymbolToken(fixedElementField, fieldAccess.Syntax);
                }
            }

            EmitPopIfUnused(used);
            return tempOpt;
        }
    }
}
