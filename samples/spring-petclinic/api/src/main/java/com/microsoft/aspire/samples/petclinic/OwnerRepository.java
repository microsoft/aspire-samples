package com.microsoft.aspire.samples.petclinic;

import java.util.List;
import java.util.Optional;

import jakarta.persistence.LockModeType;

import org.springframework.data.jpa.repository.EntityGraph;
import org.springframework.data.jpa.repository.JpaRepository;
import org.springframework.data.jpa.repository.Lock;

public interface OwnerRepository extends JpaRepository<Owner, Long> {
    @EntityGraph(attributePaths = "pets")
    List<Owner> findAllByOrderByLastNameAscFirstNameAsc();

    @EntityGraph(attributePaths = "pets")
    List<Owner> findByLastNameStartingWithIgnoreCaseOrderByLastNameAscFirstNameAsc(String lastName);

    @EntityGraph(attributePaths = "pets")
    Optional<Owner> findWithPetsById(Long id);

    /** Locks the owner's row until the transaction ends ({@code select ... for update}). */
    @Lock(LockModeType.PESSIMISTIC_WRITE)
    Optional<Owner> findLockedById(Long id);

    Optional<Owner> findByRegistrationKey(String registrationKey);
}
