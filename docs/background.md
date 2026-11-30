## Background

The topic of what exactly constitutes a Unit Test vs an Integration Test is nuanced, but in general, a Unit Test works entirely with in-memory objects. It does not have a connection to a SQL database and it should not mutate any external state beyond the scope of the unit test.

There are many techniques to extract core logic into separate functions and components, so it can be tested by unit tests. One example is the Repository pattern, where we create an abstraction over the persistence layer, allowing unit tests to provide an in-memory fake or mock object as a stand-in for the database.

In Octopus Server - like the majority of database-backed application - correctness depends not just on the application code being correct, but the SQL statements the code issues against the database. Exercising the application with a stand-in for the database only covers half of the picture.

We end up needing to have a class of tests which execute on top of a real SQL database, to cover the parts where SQL correctness is important.

## Historic Context

The problem with testing on top of a real database is that it can be **slow** and very prone to having **flaky tests**.

Octopus Server historically took a path which seems to be common, it plays out in many other codebases any programming language:

- Start by having a small set of tests which create one database. Tests execute against this single database, which is fine.
- As the number and complexity of tests grow, two problems gradually creep up on the codebase, often at the same time:
  - Tests take more and more time to execute. This slows the rate at which the team can run CI builds, impeding velocity
  - Tests become increasingly brittle. If one test leaves behind something in the database, it can cause future tests to fail, and the more tests you have, the more likely this is to happen.
- We react to poor performance by running tests in parallel against a shared single database. This improves performance, but _increases_ brittleness. In addition to problems caused by improper test-cleanup, we now also have to worry about temporary side-effects from one test affecting another running concurrently with it.
- We react to brittleness by attempting to create more elaborate systems to clean things up, such as attempting to do it automatically in framework/helper code, or by attempting to run each test in a separate database transaction, and rolling it back at the end of the test.
  - These systems can be effective in some cases, but overall they create more problems. For example a test strategy that relies on a rolled-back transaction to achieve isolation cannot be used in parts of the code that need more than one transaction.

In 2025, Octopus Server's internal CI build and test pipelines were struggling with flaky tests and poor performance.

We had a large number (roughly 7,000) of what we called "Shared-Cluster Integration Tests"

- We would launch a single shared Octopus Server instance; This was essentially a full Server with all subsystems active, running in an end-to-end-test style manner, but inside the test process so tests could access components from the server's IOC container.
- To achieve test isolation, we would give each test its own [Space](https://octopus.com/docs/administration/spaces/) (A space is a permission/isolation boundary within Server)
- We would then exercise each piece of functionality by either resolving relevant compoonents from the IOC container and invoking them, or by issuing HTTP requests to the REST API.

## Key problems

- The shared cluster instance took about 10 seconds to start. This was not a problem for CI builds, but for the local developer experience, a 10 second wait any time you ran a test was unpleasant.
- Space isolation is flawed. For example, some parts of Octopus, such as the Task Queue do not live within a single space. We also have many configuration settings which apply to the entire server, not just within a space.
  - Even for code paths which were logically separated by Space, the underlying SQL database tables were shared; Operations performed by a test in one space could take locks out on tables which could cause other tests to deadlock.
- Background work engines were a recurring problem. A test could do something which put work onto a Message Bus, then the test might complete. The message bus could be running asynchronously and start processing that work long after the test which generated it had finished; this could impact subsequent tests.

## A new approach

Our primary idea was could we create a test framework where:
- Background work was not permitted
- Each test was given an entire server instance and database of its own
- To achieve parallelism, create and use multiple databases rather than sharing a single one
- To achieve isolation, completely reset the database state between tests

The key problem becomes, **how do you efficiently set up an entire server instance and clean database, 7000 times in a test run?**

Achieving isolation at the application level depends a lot on the specifics of how your code is structured, such as how it uses IOC containers, singleton/shared data, and more. How we achieve it for Octopus Server it is outside the scope of this library. 

This library gives us the database half of that picture, in a re-usable form. The [README](../README.md) and [Reference](./reference.md) contain more information.
