// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable disable

#region Assembly Microsoft.VisualStudio.Debugger.Engine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a
// References\Debugger\v2.0\Microsoft.VisualStudio.Debugger.Engine.dll

#endregion

using Microsoft.VisualStudio.Debugger.CallStack;

namespace Microsoft.VisualStudio.Debugger.Evaluation
{
    public class DkmFailedEvaluationResult : DkmEvaluationResult
    {
        public readonly string ErrorMessage;

        private DkmFailedEvaluationResult(
            DkmInspectionContext inspectionContext,
            DkmStackWalkFrame stackFrame,
            string name,
            string fullName,
            string errorMessage,
            DkmEvaluationResultFlags flags,
            string type,
            DkmDataItem dataItem,
            DkmEvaluationResultGroupKind groupKind) :
            base(inspectionContext, stackFrame, name, fullName, flags, type, dataItem, groupKind)
        {
            this.ErrorMessage = errorMessage;
        }

        public static DkmFailedEvaluationResult Create(
            DkmInspectionContext InspectionContext,
            DkmStackWalkFrame StackFrame,
            string Name,
            string FullName,
            string ErrorMessage,
            DkmEvaluationResultFlags Flags,
            string Type,
            DkmDataItem DataItem)
        {
            return Create(InspectionContext, StackFrame, Name, FullName, DkmEvaluationResultGroupKind.Unknown,
                ErrorMessage, Flags, Type, DkmEvaluationResultCategory.Other, DataItem);
        }

        public static DkmFailedEvaluationResult Create(
            DkmInspectionContext InspectionContext,
            DkmStackWalkFrame StackFrame,
            string Name,
            string FullName,
            DkmEvaluationResultGroupKind GroupKind,
            string ErrorMessage,
            DkmEvaluationResultFlags Flags,
            string Type,
            DkmEvaluationResultCategory Category,
            DkmDataItem DataItem)
        {
            return new DkmFailedEvaluationResult(
                InspectionContext,
                StackFrame,
                Name,
                FullName,
                ErrorMessage,
                Flags,
                Type,
                DataItem,
                GroupKind);
        }
    }
}
