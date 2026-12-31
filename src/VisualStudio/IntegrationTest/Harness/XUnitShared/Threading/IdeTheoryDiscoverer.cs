// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Xunit.Threading
{
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using Xunit.Sdk;
    using Xunit.v3;

    public class IdeTheoryDiscoverer : TheoryDiscoverer
    {
        protected override ValueTask<IReadOnlyCollection<IXunitTestCase>> CreateTestCasesForDataRow(ITestFrameworkDiscoveryOptions discoveryOptions, IXunitTestMethod testMethod, ITheoryAttribute theoryAttribute, ITheoryDataRow dataRow, object?[] testMethodArguments, string? index)
        {
            var testCases = new List<IXunitTestCase>();
            var details = TestIntrospectionHelper.GetTestCaseDetailsForTheoryDataRow(discoveryOptions, testMethod, theoryAttribute, dataRow, testMethodArguments);
            var traits = TestIntrospectionHelper.GetTraits(testMethod, dataRow);
            foreach (var supportedInstance in IdeFactDiscoverer.GetSupportedInstances(testMethod, theoryAttribute))
            {
                testCases.Add(new IdeTestCase(
                    testMethod,
                    details.TestCaseDisplayName,
                    supportedInstance,
                    details.Explicit,
                    details.SkipExceptions,
                    details.SkipReason,
                    details.SkipType,
                    details.SkipUnless,
                    details.SkipWhen,
                    traits,
                    testMethodArguments,
                    details.SourceFilePath,
                    details.SourceLineNumber,
                    details.Timeout));
            }

            return new ValueTask<IReadOnlyCollection<IXunitTestCase>>(testCases);
        }

        protected override ValueTask<IReadOnlyCollection<IXunitTestCase>> CreateTestCasesForTheory(ITestFrameworkDiscoveryOptions discoveryOptions, IXunitTestMethod testMethod, ITheoryAttribute theoryAttribute)
        {
            var testCases = new List<IXunitTestCase>();
            var details = TestIntrospectionHelper.GetTestCaseDetails(discoveryOptions, testMethod, theoryAttribute);
            var traits = TestIntrospectionHelper.GetTraits(testMethod, dataRow: null);
            foreach (var supportedInstance in IdeFactDiscoverer.GetSupportedInstances(testMethod, theoryAttribute))
            {
                testCases.Add(new IdeTheoryTestCase(
                    testMethod,
                    details.TestCaseDisplayName,
                    supportedInstance,
                    details.Explicit,
                    details.SkipExceptions,
                    details.SkipReason,
                    details.SkipType,
                    details.SkipUnless,
                    details.SkipWhen,
                    traits,
                    details.SourceFilePath,
                    details.SourceLineNumber,
                    details.Timeout));
            }

            return new ValueTask<IReadOnlyCollection<IXunitTestCase>>(testCases);
        }
    }
}
