// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 suite "replay" (migration design section 3, G9 row; section 10 item 12): the release's ProtocolReplay tests
// (legacy/ProtocolReplay.Tests/LaunchProtocolReplayTests.cs, unchanged and pinned in tests/offline/parts/suites.json) use
// xUnit 2.9.2, which the offline gates cannot restore (no NuGet). This file supplies exactly the xUnit surface that test
// file uses, with xUnit's semantics: [Fact], Assert.True/False with an optional message, Assert.Equal (default equality),
// Assert.NotNull, Assert.StartsWith and Assert.Contains with a StringComparison. A failed assertion throws
// Xunit.Sdk.XunitException, which ReplayRunner.cs reports as a FAIL line. Nothing else of xUnit is emulated; a test file
// that needs more does not compile, and G9 then fails the suite.
using System;
using System.Collections.Generic;

namespace Xunit
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class FactAttribute : Attribute
    {
        public string? Skip { get; set; }
    }

    public static class Assert
    {
        public static void True(bool condition) => True(condition, null);

        public static void True(bool condition, string? userMessage)
        {
            if (!condition)
                throw new Sdk.XunitException("Assert.True() Failure" + Tail(userMessage));
        }

        public static void False(bool condition) => False(condition, null);

        public static void False(bool condition, string? userMessage)
        {
            if (condition)
                throw new Sdk.XunitException("Assert.False() Failure" + Tail(userMessage));
        }

        public static void Equal<T>(T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Sdk.XunitException("Assert.Equal() Failure: expected <" + expected + "> but got <" + actual + ">");
        }

        public static void NotNull(object? @object)
        {
            if (@object is null)
                throw new Sdk.XunitException("Assert.NotNull() Failure: value is null");
        }

        public static void StartsWith(string? expectedStartString, string? actualString, StringComparison comparisonType)
        {
            if (expectedStartString is null || actualString is null || !actualString.StartsWith(expectedStartString, comparisonType))
                throw new Sdk.XunitException("Assert.StartsWith() Failure: <" + actualString + "> does not start with <" + expectedStartString + ">");
        }

        public static void Contains(string expectedSubstring, string? actualString, StringComparison comparisonType)
        {
            if (actualString is null || actualString.IndexOf(expectedSubstring, comparisonType) < 0)
                throw new Sdk.XunitException("Assert.Contains() Failure: <" + expectedSubstring + "> not found in <" + actualString + ">");
        }

        static string Tail(string? userMessage) => string.IsNullOrEmpty(userMessage) ? "" : ": " + userMessage;
    }
}

namespace Xunit.Sdk
{
    public sealed class XunitException : Exception
    {
        public XunitException(string message) : base(message) { }
    }
}
